using Newtonsoft.Json;

namespace ProfileVerificationApi.Models
{
    /// <summary>
    /// Internal outcome of a validation run. Not serialized; the controller maps it to an HTTP status code.
    /// </summary>
    public enum ProfileValidationOutcome
    {
        Accepted,
        RejectedExplicitContent,
        RejectedNoFace,
        ManualReview,
        InvalidImage,
        FileTooLarge,
        ServiceUnavailable
    }

    /// <summary>
    /// JSON body returned by POST /api/profile/validate.
    /// Property names are fixed with [JsonProperty] so the API returns camelCase
    /// without changing the serializer settings of the rest of your project.
    /// </summary>
    public sealed class ProfileValidationResult
    {
        [JsonProperty("valid")]
        public bool Valid { get; set; }

        [JsonProperty("nsfwDetected")]
        public bool NsfwDetected { get; set; }

        [JsonProperty("faceDetected")]
        public bool FaceDetected { get; set; }

        [JsonProperty("message")]
        public string Message { get; set; }

        /// <summary>Only written to JSON when true (borderline NSFW score).</summary>
        [JsonProperty("requiresManualReview", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool RequiresManualReview { get; set; }

        [JsonIgnore]
        public ProfileValidationOutcome Outcome { get; set; }

        public static ProfileValidationResult Accepted()
        {
            return new ProfileValidationResult
            {
                Valid = true, NsfwDetected = false, FaceDetected = true,
                Message = "Profile picture accepted",
                Outcome = ProfileValidationOutcome.Accepted
            };
        }

        public static ProfileValidationResult ExplicitContent()
        {
            return new ProfileValidationResult
            {
                Valid = false, NsfwDetected = true, FaceDetected = false,
                Message = "Explicit content is not allowed",
                Outcome = ProfileValidationOutcome.RejectedExplicitContent
            };
        }

        public static ProfileValidationResult NoFace()
        {
            return new ProfileValidationResult
            {
                Valid = false, NsfwDetected = false, FaceDetected = false,
                Message = "No actual human face detected",
                Outcome = ProfileValidationOutcome.RejectedNoFace
            };
        }

        public static ProfileValidationResult ManualReview(bool faceDetected)
        {
            return new ProfileValidationResult
            {
                Valid = false, NsfwDetected = false, FaceDetected = faceDetected,
                RequiresManualReview = true,
                Message = "Profile picture has been flagged for manual review",
                Outcome = ProfileValidationOutcome.ManualReview
            };
        }

        public static ProfileValidationResult InvalidImage()
        {
            return new ProfileValidationResult
            {
                Valid = false, NsfwDetected = false, FaceDetected = false,
                Message = "Invalid image",
                Outcome = ProfileValidationOutcome.InvalidImage
            };
        }

        public static ProfileValidationResult TooLarge(long maxBytes)
        {
            return new ProfileValidationResult
            {
                Valid = false, NsfwDetected = false, FaceDetected = false,
                Message = "Image exceeds the maximum size of " + (maxBytes / (1024 * 1024)) + " MB",
                Outcome = ProfileValidationOutcome.FileTooLarge
            };
        }

        /// <summary>
        /// Used when a model is missing or inference fails. The image is never treated as safe.
        /// </summary>
        public static ProfileValidationResult Unavailable()
        {
            return new ProfileValidationResult
            {
                Valid = false, NsfwDetected = false, FaceDetected = false,
                Message = "Image could not be verified right now. Please try again later.",
                Outcome = ProfileValidationOutcome.ServiceUnavailable
            };
        }
    }
}
