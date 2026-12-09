using System;
using ProfileVerificationApi.Infrastructure;
using ProfileVerificationApi.Services;

namespace ProfileVerificationApi
{
    /// <summary>
    /// Composition root for profile picture validation. Creates the settings and the two ML services
    /// exactly once per application (thread-safe Lazy&lt;T&gt;), so ONNX sessions and YuNet detectors are
    /// never created per request.
    ///
    /// Call ProfileValidationConfig.Initialize() from Application_Start to load the models at start-up.
    /// If a model fails to load, the error is logged, the rest of your API keeps working, and the
    /// validate endpoint answers 503 for every upload (it never accepts an image it could not check).
    /// </summary>
    public static class ProfileValidationConfig
    {
        private static readonly Lazy<ProfileValidationSettings> SettingsLazy =
            new Lazy<ProfileValidationSettings>(ProfileValidationSettings.FromWebConfig, true);

        private static readonly Lazy<NsfwDetectionService> NsfwLazy =
            new Lazy<NsfwDetectionService>(() => new NsfwDetectionService(SettingsLazy.Value), true);

        private static readonly Lazy<FaceDetectionService> FaceLazy =
            new Lazy<FaceDetectionService>(() => new FaceDetectionService(SettingsLazy.Value), true);

        // Lazy<T> with isThreadSafe=true caches a constructor exception, so a missing model fails fast on
        // every request instead of retrying the expensive load each time. Fix the model and recycle the app.
        private static readonly Lazy<IProfileValidationService> ServiceLazy =
            new Lazy<IProfileValidationService>(() => new ProfileValidationService(
                SettingsLazy.Value,
                () => NsfwLazy.Value,
                () => FaceLazy.Value), true);

        public static IProfileValidationService ValidationService
        {
            get { return ServiceLazy.Value; }
        }

        /// <summary>Loads both models now. Safe to call more than once.</summary>
        public static void Initialize()
        {
            try
            {
                var settings = SettingsLazy.Value;
                var nsfw = NsfwLazy.Value;
                var face = FaceLazy.Value;
                ValidationLog.Info("Profile validation ready.");
            }
            catch (Exception ex)
            {
                ValidationLog.Error("Profile validation failed to initialise. Uploads will be refused (503) until this is fixed.", ex);
            }
        }

        /// <summary>Call from Application_End to release native resources.</summary>
        public static void Shutdown()
        {
            if (NsfwLazy.IsValueCreated) NsfwLazy.Value.Dispose();
            if (FaceLazy.IsValueCreated) FaceLazy.Value.Dispose();
        }
    }
}
