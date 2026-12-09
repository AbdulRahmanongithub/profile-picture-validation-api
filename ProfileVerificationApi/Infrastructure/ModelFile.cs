using System;
using System.IO;
using System.Security.Cryptography;

namespace ProfileVerificationApi.Infrastructure
{
    internal static class ModelFile
    {
        /// <summary>
        /// Throws if the model file is missing, empty, a Git LFS pointer, or (when expectedSha256 is set)
        /// does not match the expected hash. Called once at start-up, never per request.
        /// </summary>
        public static void EnsureValid(string path, string expectedSha256, string displayName)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException(displayName + " model file not found. See README section 'Download the models'.", path);

            var info = new FileInfo(path);
            if (info.Length < 100 * 1024)
                throw new InvalidDataException(displayName + " model at '" + path + "' is only " + info.Length +
                    " bytes. This is usually a Git LFS pointer or an HTML error page, not the real model.");

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                string actual;
                using (var sha = SHA256.Create())
                using (var fs = File.OpenRead(path))
                {
                    actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                }
                if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(displayName + " model hash mismatch. Expected " + expectedSha256 + ", got " + actual + ".");
            }
        }
    }
}
