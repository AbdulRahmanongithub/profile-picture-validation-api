using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;
using ProfileVerificationApi.Infrastructure;
using ProfileVerificationApi.Models;

namespace ProfileVerificationApi.Services
{
    public interface INsfwDetectionService
    {
        /// <summary>
        /// Runs the NudeNet detector on a decoded 3-channel BGR image.
        /// Throws on any failure; callers must treat an exception as "not verified", never as safe.
        /// </summary>
        NsfwDetectionResult Detect(Mat bgrImage);
    }

    /// <summary>
    /// NudeNet v3 detector (YOLOv8 exported to ONNX) run with Microsoft.ML.OnnxRuntime.
    ///
    /// Model contract (checked at start-up):
    ///   input  "images"  float32 [1, 3, S, S]  RGB, 0..1, image padded right/bottom to a square with black
    ///   output "output0" float32 [1, 22, N]     rows 0-3 = cx, cy, w, h (model pixels), rows 4-21 = 18 class scores
    /// Pre/post-processing mirrors nudenet.py from the official NudeNet 3.4.x package.
    ///
    /// One InferenceSession is created for the lifetime of the app. InferenceSession.Run is thread-safe,
    /// so requests share it; a semaphore caps how many inferences run at once to bound CPU and memory.
    /// </summary>
    public sealed class NsfwDetectionService : INsfwDetectionService, IDisposable
    {
        // Order is fixed by the trained model (NudeNet 3.x). Do not reorder.
        public static readonly string[] Labels =
        {
            "FEMALE_GENITALIA_COVERED",
            "FACE_FEMALE",
            "BUTTOCKS_EXPOSED",
            "FEMALE_BREAST_EXPOSED",
            "FEMALE_GENITALIA_EXPOSED",
            "MALE_BREAST_EXPOSED",
            "ANUS_EXPOSED",
            "FEET_EXPOSED",
            "BELLY_COVERED",
            "FEET_COVERED",
            "ARMPITS_COVERED",
            "ARMPITS_EXPOSED",
            "FACE_MALE",
            "BELLY_EXPOSED",
            "MALE_GENITALIA_EXPOSED",
            "ANUS_COVERED",
            "FEMALE_BREAST_COVERED",
            "BUTTOCKS_COVERED"
        };

        // NudeNet ignores anything below this; kept for the per-label log only.
        private const float DetectionFloor = 0.20f;
        private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(30);

        private readonly ProfileValidationSettings _settings;
        private readonly InferenceSession _session;
        private readonly SessionOptions _sessionOptions;
        private readonly string _inputName;
        private readonly string _outputName;
        private readonly int _inputSize;
        private readonly SemaphoreSlim _gate;
        private readonly bool[] _isExplicit;

        public NsfwDetectionService(ProfileValidationSettings settings)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            _settings = settings;
            _inputSize = settings.NsfwInputSize;

            foreach (string label in settings.NsfwExplicitLabels)
            {
                if (Array.IndexOf(Labels, label) < 0)
                    throw new InvalidOperationException("Unknown NudeNet label in ProfileValidation:NsfwExplicitLabels: " + label);
            }
            _isExplicit = Labels.Select(l => settings.NsfwExplicitLabels.Contains(l)).ToArray();

            NativeLibraryLoader.EnsureLoaded();
            ModelFile.EnsureValid(settings.NsfwModelPath, settings.NsfwModelSha256, "NudeNet NSFW");

            _sessionOptions = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                IntraOpNumThreads = settings.OnnxIntraOpThreads
            };

            try
            {
                _session = new InferenceSession(settings.NsfwModelPath, _sessionOptions);

                if (_session.InputMetadata.Count != 1 || _session.OutputMetadata.Count != 1)
                    throw new InvalidOperationException("NSFW model must have exactly one input and one output.");

                _inputName = _session.InputMetadata.Keys.First();
                _outputName = _session.OutputMetadata.Keys.First();

                int[] outDims = _session.OutputMetadata[_outputName].Dimensions;
                if (outDims.Length != 3 || (outDims[1] > 0 && outDims[1] != 4 + Labels.Length))
                    throw new InvalidOperationException(
                        "NSFW model output shape [" + string.Join(",", outDims) + "] is not a NudeNet v3 detector ([1, 22, N]).");

                _gate = new SemaphoreSlim(settings.MaxConcurrentInferences, settings.MaxConcurrentInferences);

                // Warm-up run so the first real request is not slow and so a broken model fails at start-up.
                using (var blank = new Mat(_inputSize, _inputSize, MatType.CV_8UC3, Scalar.All(0)))
                {
                    Detect(blank);
                }

                ValidationLog.Info("NSFW model loaded: " + settings.NsfwModelPath + " (input " + _inputSize + "x" + _inputSize + ")");
            }
            catch
            {
                if (_session != null) _session.Dispose();
                _sessionOptions.Dispose();
                throw;
            }
        }

        public NsfwDetectionResult Detect(Mat bgrImage)
        {
            if (bgrImage == null || bgrImage.Empty()) throw new ArgumentException("Image is empty.", "bgrImage");
            if (bgrImage.Type() != MatType.CV_8UC3) throw new ArgumentException("Expected an 8-bit 3-channel BGR image.", "bgrImage");

            int origW = bgrImage.Cols, origH = bgrImage.Rows;
            int maxSide = Math.Max(origW, origH);
            double scale = (double)_inputSize / maxSide;   // model pixels per original pixel

            float[] input = Preprocess(bgrImage, scale);

            float[] output;
            long[] shape;

            if (!_gate.Wait(GateTimeout))
                throw new TimeoutException("Timed out waiting for an NSFW inference slot.");
            try
            {
                using (var inputValue = OrtValue.CreateTensorValueFromMemory(input, new long[] { 1, 3, _inputSize, _inputSize }))
                using (var runOptions = new RunOptions())
                using (var results = _session.Run(runOptions, new[] { _inputName }, new[] { inputValue }, new[] { _outputName }))
                {
                    OrtValue result = results.First();
                    shape = result.GetTensorTypeAndShape().Shape;
                    output = result.GetTensorDataAsSpan<float>().ToArray();
                }
            }
            finally
            {
                _gate.Release();
            }

            return Postprocess(output, shape, scale, origW, origH);
        }

        /// <summary>
        /// Letterbox exactly like NudeNet: scale the longest side to S, pad right/bottom with black to S x S,
        /// BGR -> RGB, divide by 255, HWC -> CHW.
        /// (NudeNet pads first and then resizes; resizing first is equivalent and avoids allocating a huge
        /// square buffer for large uploads.)
        /// </summary>
        private float[] Preprocess(Mat bgr, double scale)
        {
            int s = _inputSize;
            int newW = Math.Max(1, Math.Min(s, (int)Math.Round(bgr.Cols * scale)));
            int newH = Math.Max(1, Math.Min(s, (int)Math.Round(bgr.Rows * scale)));

            var pixels = new byte[s * s * 3];
            using (var resized = new Mat())
            using (var padded = new Mat())
            {
                Cv2.Resize(bgr, resized, new Size(newW, newH), 0, 0, InterpolationFlags.Linear);
                Cv2.CopyMakeBorder(resized, padded, 0, s - newH, 0, s - newW, BorderTypes.Constant, Scalar.All(0));

                if (!padded.IsContinuous() || padded.Rows != s || padded.Cols != s)
                    throw new InvalidOperationException("Unexpected preprocessed image layout.");
                Marshal.Copy(padded.Data, pixels, 0, pixels.Length);
            }

            int plane = s * s;
            var tensor = new float[3 * plane];
            const float inv255 = 1f / 255f;
            for (int i = 0, p = 0; i < plane; i++, p += 3)
            {
                tensor[i] = pixels[p + 2] * inv255;             // R
                tensor[plane + i] = pixels[p + 1] * inv255;     // G
                tensor[2 * plane + i] = pixels[p] * inv255;     // B
            }
            return tensor;
        }

        private NsfwDetectionResult Postprocess(float[] output, long[] shape, double scale, int origW, int origH)
        {
            if (shape.Length != 3 || shape[0] != 1 || shape[1] != 4 + Labels.Length)
                throw new InvalidOperationException("Unexpected NSFW model output shape [" + string.Join(",", shape) + "].");

            int numClasses = Labels.Length;
            int n = (int)shape[2];
            if (output.Length != (4 + numClasses) * n)
                throw new InvalidOperationException("NSFW model output length does not match its shape.");

            var bestScore = new float[numClasses];
            var bestAnchor = new int[numClasses];
            for (int c = 0; c < numClasses; c++) bestAnchor[c] = -1;

            // Layout is channel-major: value(channel, anchor) = output[channel * n + anchor]
            for (int c = 0; c < numClasses; c++)
            {
                int rowOffset = (4 + c) * n;
                for (int a = 0; a < n; a++)
                {
                    float v = output[rowOffset + a];
                    if (float.IsNaN(v)) throw new InvalidOperationException("NSFW model returned NaN.");
                    if (v > bestScore[c]) { bestScore[c] = v; bestAnchor[c] = a; }
                }
            }

            var labels = new List<NsfwLabelScore>();
            float maxExplicit = 0f;
            string maxExplicitLabel = null;
            double toOrig = 1.0 / scale;

            for (int c = 0; c < numClasses; c++)
            {
                if (_isExplicit[c] && bestScore[c] > maxExplicit)
                {
                    maxExplicit = bestScore[c];
                    maxExplicitLabel = Labels[c];
                }

                if (bestScore[c] < DetectionFloor || bestAnchor[c] < 0) continue;

                int a = bestAnchor[c];
                double cx = output[a], cy = output[n + a], w = output[2 * n + a], h = output[3 * n + a];
                int x = Clamp((int)((cx - w / 2) * toOrig), 0, origW);
                int y = Clamp((int)((cy - h / 2) * toOrig), 0, origH);
                int bw = Clamp((int)(w * toOrig), 0, origW - x);
                int bh = Clamp((int)(h * toOrig), 0, origH - y);

                labels.Add(new NsfwLabelScore { Label = Labels[c], Score = bestScore[c], Box = new[] { x, y, bw, bh } });
            }

            NsfwVerdict verdict;
            if (maxExplicit >= _settings.NsfwRejectThreshold) verdict = NsfwVerdict.Explicit;
            else if (maxExplicit >= _settings.NsfwReviewThreshold) verdict = NsfwVerdict.Borderline;
            else verdict = NsfwVerdict.Safe;

            return new NsfwDetectionResult
            {
                Verdict = verdict,
                MaxExplicitScore = maxExplicit,
                MaxExplicitLabel = maxExplicitLabel,
                Labels = labels.OrderByDescending(l => l.Score).ToList()
            };
        }

        private static int Clamp(int v, int min, int max)
        {
            return v < min ? min : (v > max ? max : v);
        }

        public void Dispose()
        {
            _session.Dispose();
            _sessionOptions.Dispose();
            _gate.Dispose();
        }
    }
}
