using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Configuration;
using System.Web.Hosting;

namespace ProfileVerificationApi.Services
{
    /// <summary>
    /// All tunable values, read once from &lt;appSettings&gt; in Web.config (keys start with "ProfileValidation:").
    /// Every key has a safe default, so only model paths normally need setting.
    /// </summary>
    public sealed class ProfileValidationSettings
    {
        // ---- Upload limits ----
        public long MaxFileBytes { get; set; }
        public long MaxPixels { get; set; }
        public int MaxDimension { get; set; }

        // ---- NSFW (NudeNet) ----
        public string NsfwModelPath { get; set; }
        public string NsfwModelSha256 { get; set; }
        public int NsfwInputSize { get; set; }
        public float NsfwRejectThreshold { get; set; }
        public float NsfwReviewThreshold { get; set; }
        public ISet<string> NsfwExplicitLabels { get; set; }
        public int OnnxIntraOpThreads { get; set; }
        public int MaxConcurrentInferences { get; set; }

        // ---- Face (YuNet) ----
        public string FaceModelPath { get; set; }
        public string FaceModelSha256 { get; set; }
        public float FaceScoreThreshold { get; set; }
        public float FaceNmsThreshold { get; set; }
        public int FaceDetectionMaxSide { get; set; }
        public int MinFaceSizePx { get; set; }
        public double MinFaceAreaRatio { get; set; }
        public bool RejectIllustratedFaces { get; set; }
        public double IllustrationFlatnessThreshold { get; set; }
        public double IllustrationColorDiversityThreshold { get; set; }
        public int FaceDetectorPoolSize { get; set; }

        public static ProfileValidationSettings FromWebConfig()
        {
            NameValueCollection a = WebConfigurationManager.AppSettings;
            const string p = "ProfileValidation:";

            return new ProfileValidationSettings
            {
                MaxFileBytes = GetLong(a, p + "MaxFileBytes", 10L * 1024 * 1024),
                MaxPixels = GetLong(a, p + "MaxPixels", 40000000L),          // 40 MP
                MaxDimension = GetInt(a, p + "MaxDimension", 12000),

                NsfwModelPath = ResolvePath(a[p + "NsfwModelPath"] ?? "~/App_Data/Models/320n.onnx"),
                NsfwModelSha256 = (a[p + "NsfwModelSha256"] ?? "").Trim(),
                NsfwInputSize = GetInt(a, p + "NsfwInputSize", 320),
                NsfwRejectThreshold = GetFloat(a, p + "NsfwRejectThreshold", 0.50f),
                NsfwReviewThreshold = GetFloat(a, p + "NsfwReviewThreshold", 0.25f),
                NsfwExplicitLabels = new HashSet<string>(
                    (a[p + "NsfwExplicitLabels"] ??
                     "FEMALE_GENITALIA_EXPOSED,MALE_GENITALIA_EXPOSED,ANUS_EXPOSED,FEMALE_BREAST_EXPOSED,BUTTOCKS_EXPOSED")
                    .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim().ToUpperInvariant()),
                    StringComparer.OrdinalIgnoreCase),
                OnnxIntraOpThreads = GetInt(a, p + "OnnxIntraOpThreads", Math.Max(1, Math.Min(4, Environment.ProcessorCount))),
                MaxConcurrentInferences = GetInt(a, p + "MaxConcurrentInferences", Math.Max(1, Environment.ProcessorCount / 2)),

                FaceModelPath = ResolvePath(a[p + "FaceModelPath"] ?? "~/App_Data/Models/face_detection_yunet_2023mar.onnx"),
                FaceModelSha256 = (a[p + "FaceModelSha256"] ?? "").Trim(),
                FaceScoreThreshold = GetFloat(a, p + "FaceScoreThreshold", 0.90f),
                FaceNmsThreshold = GetFloat(a, p + "FaceNmsThreshold", 0.30f),
                FaceDetectionMaxSide = GetInt(a, p + "FaceDetectionMaxSide", 960),
                MinFaceSizePx = GetInt(a, p + "MinFaceSizePx", 40),
                MinFaceAreaRatio = GetDouble(a, p + "MinFaceAreaRatio", 0.005),
                RejectIllustratedFaces = GetBool(a, p + "RejectIllustratedFaces", true),
                IllustrationFlatnessThreshold = GetDouble(a, p + "IllustrationFlatnessThreshold", 0.45),
                IllustrationColorDiversityThreshold = GetDouble(a, p + "IllustrationColorDiversityThreshold", 0.06),
                FaceDetectorPoolSize = GetInt(a, p + "FaceDetectorPoolSize", Math.Max(1, Math.Min(4, Environment.ProcessorCount)))
            }.Validate();
        }

        private ProfileValidationSettings Validate()
        {
            if (NsfwReviewThreshold > NsfwRejectThreshold)
                throw new InvalidOperationException("ProfileValidation:NsfwReviewThreshold must be <= NsfwRejectThreshold.");
            if (NsfwRejectThreshold <= 0f || NsfwRejectThreshold > 1f)
                throw new InvalidOperationException("ProfileValidation:NsfwRejectThreshold must be in (0, 1].");
            if (NsfwInputSize < 32 || NsfwInputSize % 32 != 0)
                throw new InvalidOperationException("ProfileValidation:NsfwInputSize must be a multiple of 32 (320 for 320n.onnx, 640 for 640m.onnx).");
            if (NsfwExplicitLabels.Count == 0)
                throw new InvalidOperationException("ProfileValidation:NsfwExplicitLabels must not be empty.");
            return this;
        }

        private static string ResolvePath(string path)
        {
            if (path.StartsWith("~/", StringComparison.Ordinal))
            {
                string mapped = HostingEnvironment.MapPath(path);
                if (mapped != null) return mapped;
                // Not hosted (e.g. unit tests): resolve relative to the app base directory.
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path.Substring(2).Replace('/', Path.DirectorySeparatorChar));
            }
            return Path.GetFullPath(path);
        }

        private static int GetInt(NameValueCollection a, string key, int def)
        {
            int v;
            return int.TryParse(a[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        private static long GetLong(NameValueCollection a, string key, long def)
        {
            long v;
            return long.TryParse(a[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        private static float GetFloat(NameValueCollection a, string key, float def)
        {
            float v;
            return float.TryParse(a[key], NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        private static double GetDouble(NameValueCollection a, string key, double def)
        {
            double v;
            return double.TryParse(a[key], NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        private static bool GetBool(NameValueCollection a, string key, bool def)
        {
            bool v;
            return bool.TryParse(a[key], out v) ? v : def;
        }
    }
}
