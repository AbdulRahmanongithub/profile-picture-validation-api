using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Web.Http;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProfileVerificationApi.Infrastructure;
using ProfileVerificationApi.Models;
using ProfileVerificationApi.Services;

namespace ProfileVerificationApi.Controllers
{
    [RoutePrefix("api/profile")]
    public class ProfileController : ApiController
    {
        // Allowance for JSON / multipart framing on top of the image itself.
        private const long RequestOverheadBytes = 64 * 1024;

        private readonly IProfileValidationService _validationService;

        /// <summary>Used by Web API's default activator (no DI container).</summary>
        public ProfileController()
            : this(ProfileValidationConfig.ValidationService)
        {
        }

        /// <summary>Used by a DI container (Unity, Autofac, ...) or tests.</summary>
        public ProfileController(IProfileValidationService validationService)
        {
            if (validationService == null) throw new ArgumentNullException("validationService");
            _validationService = validationService;
        }

        /// <summary>
        /// POST /api/profile/validate
        /// Main input, Content-Type: application/json, body { "image": "BASE64" }.
        /// A "data:image/...;base64," prefix is allowed and "file" is accepted as an alias of "image".
        /// Also supported: multipart/form-data with the image in field "file".
        /// JPG/JPEG/PNG/WEBP, max 10 MB after base64 decoding.
        /// </summary>
        [HttpPost]
        [Route("validate")]
        public async Task<HttpResponseMessage> Validate()
        {
            if (Request.Content == null)
                return JsonResponse(HttpStatusCode.BadRequest, ProfileValidationResult.InvalidImage());

            long maxFile = _validationService.MaxFileBytes;
            bool isMultipart = Request.Content.IsMimeMultipartContent("form-data");

            // Base64 inflates size by 4/3. Refuse oversized bodies before buffering them;
            // IIS limits in Web.config are the second guard.
            long maxBody = (isMultipart ? maxFile : Base64Length(maxFile)) + RequestOverheadBytes;
            long? contentLength = Request.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value > maxBody)
                return JsonResponse(HttpStatusCode.RequestEntityTooLarge, ProfileValidationResult.TooLarge(maxFile));

            Tuple<byte[], HttpResponseMessage> read = isMultipart
                ? await ReadMultipartAsync(maxFile)
                : await ReadBase64JsonAsync(maxFile);
            if (read.Item2 != null) return read.Item2;

            byte[] imageBytes = read.Item1;
            if (imageBytes.Length > maxFile)
                return JsonResponse(HttpStatusCode.RequestEntityTooLarge, ProfileValidationResult.TooLarge(maxFile));

            // CPU-bound inference: run it off the request thread's synchronization context.
            ProfileValidationResult result = await Task.Run(() => _validationService.Validate(imageBytes));

            return JsonResponse(MapStatus(result.Outcome), result);
        }

        /// <summary>Reads { "image": "BASE64" } (or "file"). Bytes are kept in memory only.</summary>
        private async Task<Tuple<byte[], HttpResponseMessage>> ReadBase64JsonAsync(long maxFile)
        {
            string body;
            try
            {
                body = await Request.Content.ReadAsStringAsync();
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is InvalidOperationException || ex is System.Web.HttpException)
            {
                ValidationLog.Warn("Could not read JSON body: " + ex.Message);
                return Fail(HttpStatusCode.BadRequest, ProfileValidationResult.InvalidImage());
            }

            if (body.Length > Base64Length(maxFile) + RequestOverheadBytes)
                return Fail(HttpStatusCode.RequestEntityTooLarge, ProfileValidationResult.TooLarge(maxFile));

            string base64;
            try
            {
                JObject json = JObject.Parse(body);
                JToken token = json.GetValue("image", StringComparison.OrdinalIgnoreCase)
                               ?? json.GetValue("file", StringComparison.OrdinalIgnoreCase);
                base64 = token != null && token.Type == JTokenType.String ? (string)token : null;
            }
            catch (JsonException)
            {
                ValidationLog.Info("Request body is not valid JSON");
                return Fail(HttpStatusCode.BadRequest, ProfileValidationResult.InvalidImage());
            }

            if (string.IsNullOrWhiteSpace(base64))
            {
                ValidationLog.Info("JSON body has no \"image\" string");
                return Fail(HttpStatusCode.BadRequest, ProfileValidationResult.InvalidImage());
            }

            base64 = RemoveWhitespace(StripDataUriPrefix(base64));

            // Size check on the encoded text before allocating the decoded buffer.
            if (base64.Length > Base64Length(maxFile))
                return Fail(HttpStatusCode.RequestEntityTooLarge, ProfileValidationResult.TooLarge(maxFile));

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(base64);
            }
            catch (FormatException)
            {
                ValidationLog.Info("\"image\" is not valid base64");
                return Fail(HttpStatusCode.BadRequest, ProfileValidationResult.InvalidImage());
            }

            if (bytes.Length > maxFile)
                return Fail(HttpStatusCode.RequestEntityTooLarge, ProfileValidationResult.TooLarge(maxFile));

            return Tuple.Create(bytes, (HttpResponseMessage)null);
        }

        /// <summary>Reads the "file" part of a multipart/form-data upload, in memory only.</summary>
        private async Task<Tuple<byte[], HttpResponseMessage>> ReadMultipartAsync(long maxFile)
        {
            try
            {
                MultipartMemoryStreamProvider provider = await Request.Content.ReadAsMultipartAsync();

                HttpContent filePart = provider.Contents.FirstOrDefault(c =>
                    c.Headers.ContentDisposition != null &&
                    string.Equals((c.Headers.ContentDisposition.Name ?? "").Trim('"'), "file", StringComparison.OrdinalIgnoreCase));

                if (filePart == null)
                    return Fail(HttpStatusCode.BadRequest, ProfileValidationResult.InvalidImage());

                long? partLength = filePart.Headers.ContentLength;
                if (partLength.HasValue && partLength.Value > maxFile)
                    return Fail(HttpStatusCode.RequestEntityTooLarge, ProfileValidationResult.TooLarge(maxFile));

                byte[] bytes = await filePart.ReadAsByteArrayAsync();
                return Tuple.Create(bytes, (HttpResponseMessage)null);
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is InvalidOperationException || ex is System.Web.HttpException)
            {
                ValidationLog.Warn("Could not read multipart upload: " + ex.Message);
                return Fail(HttpStatusCode.BadRequest, ProfileValidationResult.InvalidImage());
            }
        }

        /// <summary>Removes an optional "data:image/png;base64," style prefix.</summary>
        private static string StripDataUriPrefix(string value)
        {
            string trimmed = value.TrimStart();
            if (!trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return trimmed;

            int comma = trimmed.IndexOf(',');
            if (comma < 0) return string.Empty;
            string meta = trimmed.Substring(0, comma);
            if (meta.IndexOf(";base64", StringComparison.OrdinalIgnoreCase) < 0) return string.Empty;
            return trimmed.Substring(comma + 1);
        }

        private static string RemoveWhitespace(string value)
        {
            if (!value.Any(char.IsWhiteSpace)) return value;
            var sb = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                if (!char.IsWhiteSpace(c)) sb.Append(c);
            }
            return sb.ToString();
        }

        private static long Base64Length(long byteCount)
        {
            return ((byteCount + 2) / 3) * 4;
        }

        private Tuple<byte[], HttpResponseMessage> Fail(HttpStatusCode status, ProfileValidationResult body)
        {
            return Tuple.Create((byte[])null, JsonResponse(status, body));
        }

        private static HttpStatusCode MapStatus(ProfileValidationOutcome outcome)
        {
            switch (outcome)
            {
                case ProfileValidationOutcome.Accepted:
                case ProfileValidationOutcome.RejectedExplicitContent:
                case ProfileValidationOutcome.RejectedNoFace:
                case ProfileValidationOutcome.ManualReview:
                    return HttpStatusCode.OK;               // the image was checked; the body has the decision
                case ProfileValidationOutcome.FileTooLarge:
                    return HttpStatusCode.RequestEntityTooLarge;
                case ProfileValidationOutcome.ServiceUnavailable:
                    return HttpStatusCode.ServiceUnavailable;
                default:
                    return HttpStatusCode.BadRequest;       // InvalidImage
            }
        }

        private HttpResponseMessage JsonResponse(HttpStatusCode status, ProfileValidationResult body)
        {
            // Always JSON, whatever the Accept header says, using the project's configured JSON formatter.
            return Request.CreateResponse(status, body, Configuration.Formatters.JsonFormatter);
        }
    }
}
