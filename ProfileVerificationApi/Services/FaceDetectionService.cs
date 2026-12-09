using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using OpenCvSharp;
using OpenCvSharp.Dnn;
using ProfileVerificationApi.Infrastructure;
using ProfileVerificationApi.Models;

namespace ProfileVerificationApi.Services
{
    public interface IFaceDetectionService
    {
        /// <summary>Detects real human faces in a decoded 3-channel BGR image. Throws on failure.</summary>
        FaceDetectionResult Detect(Mat bgrImage);
    }

    /// <summary>
    /// Face detection with YuNet (OpenCV's CNN face detector, face_detection_yunet_2023mar.onnx) through
    /// OpenCvSharp's FaceDetectorYN. YuNet is trained on WIDER FACE (real photographs), so it scores
    /// drawings far lower than a Haar cascade does. Each candidate face must then also pass:
    ///   1. a confidence threshold (default 0.90),
    ///   2. a minimum size, absolute and relative to the image,
    ///   3. a landmark geometry check (eyes above nose above mouth, plausible eye spacing),
    ///   4. a "photographic texture" check that rejects flat-shaded, few-colour faces typical of
    ///      cartoons, logos and illustrations.
    /// Highly realistic paintings or 3D renders can still pass; see README "Known limitations".
    ///
    /// FaceDetectorYN keeps per-call state (input size), so it is NOT thread-safe. A fixed pool of
    /// detectors is created once at start-up and each request borrows one.
    /// </summary>
    public sealed class FaceDetectionService : IFaceDetectionService, IDisposable
    {
        private static readonly TimeSpan BorrowTimeout = TimeSpan.FromSeconds(30);

        private readonly ProfileValidationSettings _settings;
        private readonly BlockingCollection<FaceDetectorYN> _pool;
        private readonly List<FaceDetectorYN> _all = new List<FaceDetectorYN>();

        public FaceDetectionService(ProfileValidationSettings settings)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            _settings = settings;

            NativeLibraryLoader.EnsureLoaded();
            ModelFile.EnsureValid(settings.FaceModelPath, settings.FaceModelSha256, "YuNet face");

            _pool = new BlockingCollection<FaceDetectorYN>(new ConcurrentBag<FaceDetectorYN>());
            try
            {
                for (int i = 0; i < settings.FaceDetectorPoolSize; i++)
                {
                    FaceDetectorYN detector = FaceDetectorYN.Create(
                        // OpenCvSharp 4.14 exposes no SetInputSize, so the input size is fixed here and images
                        // are padded to it (right/bottom) in RunDetector; face coordinates are unchanged.
                        settings.FaceModelPath, string.Empty,
                        new Size(settings.FaceDetectionMaxSide, settings.FaceDetectionMaxSide),
                        settings.FaceScoreThreshold, settings.FaceNmsThreshold, 5000,
                        Backend.OPENCV, Target.CPU);
                    if (detector == null) throw new InvalidOperationException("FaceDetectorYN.Create returned null.");
                    _all.Add(detector);
                    _pool.Add(detector);
                }

                // Warm-up so a broken model or missing native DLL fails at start-up, not on the first upload.
                using (var blank = new Mat(240, 320, MatType.CV_8UC3, Scalar.All(127)))
                {
                    Detect(blank);
                }
            }
            catch
            {
                Dispose();
                throw;
            }

            ValidationLog.Info("Face model loaded: " + settings.FaceModelPath + " (pool size " + settings.FaceDetectorPoolSize + ")");
        }

        public FaceDetectionResult Detect(Mat bgrImage)
        {
            if (bgrImage == null || bgrImage.Empty()) throw new ArgumentException("Image is empty.", "bgrImage");
            if (bgrImage.Type() != MatType.CV_8UC3) throw new ArgumentException("Expected an 8-bit 3-channel BGR image.", "bgrImage");

            // Run detection on a bounded-size copy: faster and keeps memory predictable.
            double scale = 1.0;
            int maxSide = Math.Max(bgrImage.Cols, bgrImage.Rows);
            if (maxSide > _settings.FaceDetectionMaxSide) scale = (double)_settings.FaceDetectionMaxSide / maxSide;

            Mat work = bgrImage;
            Mat resized = null;
            try
            {
                if (scale < 1.0)
                {
                    resized = new Mat();
                    Cv2.Resize(bgrImage, resized,
                        new Size(Math.Max(1, (int)Math.Round(bgrImage.Cols * scale)), Math.Max(1, (int)Math.Round(bgrImage.Rows * scale))),
                        0, 0, InterpolationFlags.Area);
                    work = resized;
                }

                float[,] raw = RunDetector(work);
                return Evaluate(work, raw, scale);
            }
            finally
            {
                if (resized != null) resized.Dispose();
            }
        }

        /// <summary>Returns N x 15 rows: x, y, w, h, 5 landmarks (x, y), score.</summary>
        private float[,] RunDetector(Mat image)
        {
            FaceDetectorYN detector;
            if (!_pool.TryTake(out detector, BorrowTimeout))
                throw new TimeoutException("Timed out waiting for a face detector.");
            try
            {
                int s = _settings.FaceDetectionMaxSide;
                using (var canvas = new Mat())
                using (var faces = new Mat())
                {
                    Cv2.CopyMakeBorder(image, canvas, 0, s - image.Rows, 0, s - image.Cols, BorderTypes.Constant, Scalar.All(0));
                    detector.Detect(canvas, faces);
                    if (faces.Empty() || faces.Rows == 0) return new float[0, 15];
                    if (faces.Cols < 15 || faces.Type() != MatType.CV_32FC1)
                        throw new InvalidOperationException("Unexpected YuNet output: " + faces.Rows + "x" + faces.Cols + " " + faces.Type());

                    var result = new float[faces.Rows, 15];
                    for (int r = 0; r < faces.Rows; r++)
                        for (int c = 0; c < 15; c++)
                            result[r, c] = faces.Get<float>(r, c);
                    return result;
                }
            }
            finally
            {
                _pool.Add(detector);
            }
        }

        /// <param name="image">The image the detector ran on (possibly downscaled).</param>
        /// <param name="scale">Detector pixels per original pixel (1.0 when not downscaled).</param>
        private FaceDetectionResult Evaluate(Mat image, float[,] raw, double scale)
        {
            var candidates = new List<DetectedFace>();
            int accepted = 0;
            double imageArea = (double)image.Cols * image.Rows;
            double minSidePx = _settings.MinFaceSizePx * scale; // MinFaceSizePx is in original-image pixels
            double toOrig = 1.0 / scale;

            for (int i = 0; i < raw.GetLength(0); i++)
            {
                float x = raw[i, 0], y = raw[i, 1], w = raw[i, 2], h = raw[i, 3], score = raw[i, 14];
                var face = new DetectedFace
                {
                    X = (int)(x * toOrig), Y = (int)(y * toOrig),
                    Width = (int)(w * toOrig), Height = (int)(h * toOrig),
                    Score = score
                };
                candidates.Add(face);

                if (score < _settings.FaceScoreThreshold) { face.RejectReason = "low score"; continue; }
                if (Math.Min(w, h) < minSidePx) { face.RejectReason = "too small"; continue; }
                if ((w * h) / imageArea < _settings.MinFaceAreaRatio) { face.RejectReason = "too small relative to image"; continue; }

                string geometryProblem = CheckLandmarks(raw, i);
                if (geometryProblem != null) { face.RejectReason = geometryProblem; continue; }

                Rect roi = ClampRect(new Rect((int)x, (int)y, (int)w, (int)h), image.Cols, image.Rows);
                if (roi.Width < 8 || roi.Height < 8) { face.RejectReason = "face box outside image"; continue; }

                double flatness, diversity;
                MeasureTexture(image, roi, out flatness, out diversity);
                face.Flatness = flatness;
                face.ColorDiversity = diversity;

                if (_settings.RejectIllustratedFaces &&
                    flatness >= _settings.IllustrationFlatnessThreshold &&
                    diversity <= _settings.IllustrationColorDiversityThreshold)
                {
                    face.RejectReason = "looks illustrated (flat shading, few colours)";
                    continue;
                }

                accepted++;
            }

            return new FaceDetectionResult
            {
                FaceDetected = accepted > 0,
                AcceptedFaceCount = accepted,
                Candidates = candidates
            };
        }

        /// <summary>
        /// YuNet landmarks: right eye (4,5), left eye (6,7), nose tip (8,9), right mouth corner (10,11),
        /// left mouth corner (12,13). Rejects anatomically implausible layouts. Tolerant of head tilt.
        /// </summary>
        private static string CheckLandmarks(float[,] f, int i)
        {
            double w = f[i, 2], h = f[i, 3];
            double rex = f[i, 4], rey = f[i, 5], lex = f[i, 6], ley = f[i, 7];
            double nx = f[i, 8], ny = f[i, 9];
            double rmx = f[i, 10], rmy = f[i, 11], lmx = f[i, 12], lmy = f[i, 13];

            double eyeDist = Math.Sqrt((lex - rex) * (lex - rex) + (ley - rey) * (ley - rey));
            if (eyeDist < 0.20 * w || eyeDist > 0.80 * w) return "implausible eye spacing";

            // Work in a frame rotated so the eye line is horizontal (handles tilted heads).
            double angle = Math.Atan2(ley - rey, lex - rex);
            double cos = Math.Cos(-angle), sin = Math.Sin(-angle);
            double ox = (rex + lex) / 2, oy = (rey + ley) / 2;
            Func<double, double, double> rotY = (px, py) => (px - ox) * sin + (py - oy) * cos;

            double noseY = rotY(nx, ny);
            double mouthY = (rotY(rmx, rmy) + rotY(lmx, lmy)) / 2;
            if (noseY < 0) { noseY = -noseY; mouthY = -mouthY; } // independent of which eye is listed first

            if (noseY <= 0.05 * eyeDist) return "nose not below eyes";
            if (mouthY <= noseY) return "mouth not below nose";
            if (mouthY > 2.5 * eyeDist || mouthY > 1.0 * h) return "implausible face proportions";
            return null;
        }

        /// <summary>
        /// Flatness: share of pixels with almost no gradient in a 112x112 face crop. Photos have shading
        /// and sensor noise (typically &lt; 0.15); flat-filled cartoons are usually &gt; 0.5.
        /// Colour diversity: distinct 15-bit colours / pixels. Cartoons use few colours.
        /// Both must indicate "illustration" before a face is rejected, to keep false rejections low.
        /// </summary>
        private static void MeasureTexture(Mat image, Rect roi, out double flatness, out double colorDiversity)
        {
            const int side = 112;
            using (var crop = new Mat(image, roi))
            using (var small = new Mat())
            using (var gray = new Mat())
            using (var gx = new Mat())
            using (var gy = new Mat())
            using (var mag = new Mat())
            using (var flatMask = new Mat())
            {
                Cv2.Resize(crop, small, new Size(side, side), 0, 0, InterpolationFlags.Area);
                Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
                Cv2.Sobel(gray, gx, MatType.CV_32F, 1, 0, 3);
                Cv2.Sobel(gray, gy, MatType.CV_32F, 0, 1, 3);
                Cv2.Magnitude(gx, gy, mag);
                Cv2.Threshold(mag, flatMask, 8.0, 1.0, ThresholdTypes.BinaryInv);
                flatness = Cv2.CountNonZero(flatMask) / (double)(side * side);

                if (!small.IsContinuous()) throw new InvalidOperationException("Unexpected crop layout.");
                var px = new byte[side * side * 3];
                Marshal.Copy(small.Data, px, 0, px.Length);
                var colours = new HashSet<int>();
                for (int p = 0; p < px.Length; p += 3)
                    colours.Add(((px[p] >> 3) << 10) | ((px[p + 1] >> 3) << 5) | (px[p + 2] >> 3));
                colorDiversity = colours.Count / (double)(side * side);
            }
        }

        private static Rect ClampRect(Rect r, int maxW, int maxH)
        {
            int x = Math.Max(0, r.X), y = Math.Max(0, r.Y);
            int right = Math.Min(maxW, r.X + r.Width), bottom = Math.Min(maxH, r.Y + r.Height);
            return new Rect(x, y, Math.Max(0, right - x), Math.Max(0, bottom - y));
        }

        public void Dispose()
        {
            foreach (FaceDetectorYN d in _all) d.Dispose();
            _all.Clear();
            if (_pool != null) _pool.Dispose();
        }
    }
}
