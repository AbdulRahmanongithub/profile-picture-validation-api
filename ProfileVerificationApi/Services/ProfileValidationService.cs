using System;
using System.Linq;
using OpenCvSharp;
using ProfileVerificationApi.Infrastructure;
using ProfileVerificationApi.Models;

namespace ProfileVerificationApi.Services
{
    public interface IProfileValidationService
    {
        /// <summary>Validates raw uploaded bytes. Never throws; failures become a structured result.</summary>
        ProfileValidationResult Validate(byte[] imageBytes);

        long MaxFileBytes { get; }
    }

    /// <summary>
    /// Runs the checks in a fixed order:
    ///   1. Verify the bytes are a real JPEG/PNG/WEBP and the canvas is within limits (no decoding yet).
    ///   2. Decode once with OpenCV.
    ///   3. NSFW detection. Explicit -> reject immediately, face detection is NOT run.
    ///   4. Real human face detection.
    ///   5. Accept (or send to manual review if step 3 was borderline).
    /// If any model is unavailable or throws, the image is never accepted.
    /// </summary>
    public sealed class ProfileValidationService : IProfileValidationService
    {
        private readonly ProfileValidationSettings _settings;
        private readonly Func<INsfwDetectionService> _nsfw;
        private readonly Func<IFaceDetectionService> _face;

        /// <param name="nsfw">Returns the shared NSFW detector; may throw if the model failed to load.</param>
        /// <param name="face">Returns the shared face detector; may throw if the model failed to load.</param>
        public ProfileValidationService(ProfileValidationSettings settings,
                                        Func<INsfwDetectionService> nsfw,
                                        Func<IFaceDetectionService> face)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            if (nsfw == null) throw new ArgumentNullException("nsfw");
            if (face == null) throw new ArgumentNullException("face");
            _settings = settings;
            _nsfw = nsfw;
            _face = face;
        }

        public long MaxFileBytes
        {
            get { return _settings.MaxFileBytes; }
        }

        public ProfileValidationResult Validate(byte[] imageBytes)
        {
            string requestId = Guid.NewGuid().ToString("N").Substring(0, 12);

            if (imageBytes == null || imageBytes.Length == 0)
                return ProfileValidationResult.InvalidImage();
            if (imageBytes.Length > _settings.MaxFileBytes)
                return ProfileValidationResult.TooLarge(_settings.MaxFileBytes);

            // ---- 1. Content sniffing + decompression-bomb guard ----
            ImageHeaderInfo header;
            if (!ImageInspector.TryInspect(imageBytes, out header))
            {
                ValidationLog.Info(requestId + " rejected: not a valid JPEG/PNG/WEBP header");
                return ProfileValidationResult.InvalidImage();
            }
            if (header.Width > _settings.MaxDimension || header.Height > _settings.MaxDimension ||
                (long)header.Width * header.Height > _settings.MaxPixels)
            {
                ValidationLog.Warn(requestId + " rejected: " + header.Format + " " + header.Width + "x" + header.Height +
                                   " exceeds pixel limits (possible decompression bomb)");
                return ProfileValidationResult.InvalidImage();
            }

            // ---- 2. Decode ----
            Mat image = null;
            try
            {
                image = Decode(imageBytes, header, requestId);
                if (image == null) return ProfileValidationResult.InvalidImage();

                // ---- 3. NSFW detection (always first) ----
                NsfwDetectionResult nsfw;
                try
                {
                    nsfw = _nsfw().Detect(image);
                }
                catch (Exception ex)
                {
                    // Fail closed: an image we could not check is never treated as safe.
                    ValidationLog.Error(requestId + " NSFW inference failed; image not accepted", ex);
                    return ProfileValidationResult.Unavailable();
                }

                ValidationLog.Info(requestId + " NSFW verdict=" + nsfw.Verdict +
                                   " maxExplicit=" + nsfw.MaxExplicitLabel + ":" + nsfw.MaxExplicitScore.ToString("0.000") +
                                   " labels=[" + string.Join(", ", nsfw.Labels.Select(l => l.Label + ":" + l.Score.ToString("0.00"))) + "]");

                if (nsfw.Verdict == NsfwVerdict.Explicit)
                    return ProfileValidationResult.ExplicitContent();   // stop: face detection is not run

                // ---- 4. Real human face detection ----
                FaceDetectionResult face;
                try
                {
                    face = _face().Detect(image);
                }
                catch (Exception ex)
                {
                    ValidationLog.Error(requestId + " face detection failed; image not accepted", ex);
                    return ProfileValidationResult.Unavailable();
                }

                ValidationLog.Info(requestId + " faces accepted=" + face.AcceptedFaceCount + " candidates=[" +
                                   string.Join(", ", face.Candidates.Select(c =>
                                       c.Score.ToString("0.00") + " flat=" + c.Flatness.ToString("0.00") +
                                       " colours=" + c.ColorDiversity.ToString("0.000") +
                                       (c.RejectReason != null ? " (" + c.RejectReason + ")" : " ok"))) + "]");

                if (!face.FaceDetected)
                    return ProfileValidationResult.NoFace();

                // ---- 5. Accept, unless the NSFW score was borderline ----
                if (nsfw.Verdict == NsfwVerdict.Borderline)
                {
                    ValidationLog.Warn(requestId + " flagged for manual review: " + nsfw.MaxExplicitLabel + "=" +
                                       nsfw.MaxExplicitScore.ToString("0.000"));
                    return ProfileValidationResult.ManualReview(true);
                }

                return ProfileValidationResult.Accepted();
            }
            catch (Exception ex)
            {
                ValidationLog.Error(requestId + " unexpected validation error; image not accepted", ex);
                return ProfileValidationResult.Unavailable();
            }
            finally
            {
                if (image != null) image.Dispose();
            }
        }

        /// <summary>
        /// Decodes to 8-bit BGR. Alpha is dropped, JPEG EXIF orientation is applied by OpenCV.
        /// Returns null for corrupt data or when the decoded size does not match the header.
        /// </summary>
        private static Mat Decode(byte[] bytes, ImageHeaderInfo header, string requestId)
        {
            Mat mat;
            try
            {
                mat = Cv2.ImDecode(bytes, ImreadModes.Color);
            }
            catch (OpenCVException ex)
            {
                ValidationLog.Info(requestId + " rejected: OpenCV could not decode image (" + ex.Message + ")");
                return null;
            }

            if (mat == null || mat.Empty())
            {
                if (mat != null) mat.Dispose();
                ValidationLog.Info(requestId + " rejected: corrupt or undecodable " + header.Format);
                return null;
            }

            // EXIF rotation can swap width and height; anything else means the header lied.
            bool sizeMatches = (mat.Cols == header.Width && mat.Rows == header.Height) ||
                               (mat.Cols == header.Height && mat.Rows == header.Width);
            if (!sizeMatches || mat.Type() != MatType.CV_8UC3)
            {
                ValidationLog.Warn(requestId + " rejected: decoded " + mat.Cols + "x" + mat.Rows + " " + mat.Type() +
                                   " does not match header " + header.Width + "x" + header.Height);
                mat.Dispose();
                return null;
            }
            return mat;
        }
    }
}
