# Profile Picture Validation API (ASP.NET Web API 2, .NET Framework 4.8)

`POST /api/profile/validate` checks an uploaded profile picture in this fixed order:

**Verify real image → NSFW detection → real human face detection → accept**

- NSFW: **NudeNet v3** detector (YOLOv8, ONNX) run in-process with **Microsoft.ML.OnnxRuntime**.
- Face: **YuNet** CNN face detector (OpenCV Zoo, ONNX) run with **OpenCvSharp `FaceDetectorYN`**, plus landmark and "photographic texture" checks to reject cartoon / illustrated faces.
- No Python, no external service. Uploads are processed in memory and never written to disk.

## 1. Project layout

```
ProfileVerificationApi.sln
ProfileVerificationApi/
  Controllers/ProfileController.cs          upload handling, size/format checks, JSON responses
  Services/ProfileValidationService.cs      orchestrates the steps (NSFW first, face second)
  Services/NsfwDetectionService.cs          NudeNet ONNX inference (pre/post-processing)
  Services/FaceDetectionService.cs          YuNet face detection + real-face checks (pooled, thread-safe)
  Services/ImageInspector.cs                magic-byte format check + header dimensions (bomb guard)
  Services/ProfileValidationSettings.cs     all thresholds from Web.config <appSettings>
  Models/ProfileValidationResult.cs         API response (valid, nsfwDetected, faceDetected, message)
  Models/DetectionModels.cs                 internal detection results
  Infrastructure/NativeLibraryLoader.cs     loads onnxruntime.dll / OpenCvSharpExtern.dll from bin
  Infrastructure/ModelFile.cs               model existence / size / optional SHA-256 check
  Infrastructure/ValidationLog.cs           logging (Trace → VS Output + App_Data log file)
  App_Start/ProfileValidationConfig.cs      creates settings + models once (composition root)
  App_Start/WebApiConfig.cs, Global.asax    Web API 2 bootstrapping
  App_Data/Models/                          put the .onnx models here
scripts/download-models.ps1                 downloads the models
samples/                                    ready-made base64 requests (see section 6)
postman/ProfileValidation.postman_collection.json
```

## 2. NuGet packages (packages.config, already listed)

| Package | Version | Why |
|---|---|---|
| Microsoft.AspNet.WebApi (+ .Core, .WebHost, .Client 6.0.0) | 5.3.0 | Web API 2 |
| Microsoft.ML.OnnxRuntime (+ .Managed) | 1.32.0 | NudeNet inference (CPU, x64) |
| OpenCvSharp4 | 4.14.0.20261127 | decoding, resizing, `FaceDetectorYN` |
| OpenCvSharp4.runtime.win | 4.14.0.20261127 | native `OpenCvSharpExtern.dll` (full build: includes the DNN module YuNet needs; do **not** use the `.slim` runtime) |
| Newtonsoft.Json | 13.0.4 | JSON |
| System.Memory 4.6.3, System.Buffers 4.6.1, System.Numerics.Vectors 4.6.1, System.Runtime.CompilerServices.Unsafe 6.1.2, System.Threading.Tasks.Extensions 4.6.3 | | dependencies of the above on .NET Framework |

Requirements: Windows x64, .NET Framework 4.8, **Microsoft Visual C++ 2015-2022 x64 Redistributable** (needed by onnxruntime.dll and OpenCvSharpExtern.dll). The app **must run as a 64-bit process**: the project sets `PlatformTarget=x64` and `Use64BitIISExpress=true`; on IIS set the app pool's *Enable 32-Bit Applications* to **False**.

## 3. Download the models

From the solution folder:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\download-models.ps1          # 320n + YuNet
powershell -ExecutionPolicy Bypass -File scripts\download-models.ps1 -Large   # also 640m
```

Or manually, into `ProfileVerificationApi\App_Data\Models\`:

| File | Source |
|---|---|
| `320n.onnx` (12,150,158 bytes, NudeNet v3, 320×320) | https://github.com/notAI-tech/NudeNet/releases/download/v3.4-weights/320n.onnx (also inside the `nudenet` pip wheel) |
| `640m.onnx` (optional, more accurate, ~3-4× slower) | https://github.com/notAI-tech/NudeNet/releases/download/v3.4-weights/640m.onnx |
| `face_detection_yunet_2023mar.onnx` (232,589 bytes, sha256 `8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4`) | https://huggingface.co/opencv/face_detection_yunet (or `models/face_detection_yunet` in github.com/opencv/opencv_zoo; use "Download", not the Git LFS pointer) |

To use 640m set `ProfileValidation:NsfwModelPath` to `~/App_Data/Models/640m.onnx` **and** `ProfileValidation:NsfwInputSize` to `640`.
The `320n.onnx` shipped in the nudenet 3.4.2 wheel has SHA-256 `c15d8273adad2d0a92f014cc69ab2d6c311a06777a55545f2c4eb46f51911f0f`. You can pin any model by putting its hash in `NsfwModelSha256` / `FaceModelSha256`.

At start-up both models are loaded once and a warm-up inference runs. If anything is wrong (missing file, LFS pointer, wrong model, 32-bit process, missing VC++ runtime) the error is written to `App_Data\profile-validation.log` and every upload gets **HTTP 503** — an image is never accepted unchecked.

## 4. Run in Visual Studio

1. Open `ProfileVerificationApi.sln` (VS 2019/2022/2026 with the *ASP.NET and web development* workload).
2. Right-click the solution → **Restore NuGet Packages**.
3. Download the models (section 3).
4. **Tools → Options → Projects and Solutions → Web Projects → "Use the 64 bit version of IIS Express"** should be ticked (the project also sets this per-project).
5. Press **F5**. IIS Express hosts the API at `https://localhost:44380/`.
6. Check `App_Data\profile-validation.log` for `NSFW model loaded`, `Face model loaded` and `Profile validation ready.`

## 5. Configuration (Web.config `<appSettings>`)

| Key | Default | Meaning |
|---|---|---|
| `MaxFileBytes` | 10485760 | max image size after base64 decoding (10 MB). IIS allows request bodies up to 14 MB on this endpoint to fit the base64 text |
| `MaxPixels` / `MaxDimension` | 40,000,000 / 12000 | decompression-bomb guard, read from the header **before** decoding |
| `NsfwRejectThreshold` | 0.50 | any explicit label ≥ this → *Explicit content is not allowed* |
| `NsfwReviewThreshold` | 0.25 | explicit label between review and reject → *flagged for manual review* (never auto-accepted) |
| `NsfwExplicitLabels` | genitalia, anus, female breast, buttocks (all `_EXPOSED`) | which NudeNet labels count as explicit |
| `FaceScoreThreshold` | 0.90 | YuNet confidence |
| `MinFaceSizePx` / `MinFaceAreaRatio` | 40 / 0.005 | ignore tiny background faces |
| `RejectIllustratedFaces` | true | enable the cartoon/illustration texture check |
| `IllustrationFlatnessThreshold` / `IllustrationColorDiversityThreshold` | 0.45 / 0.06 | a face is "illustrated" when flatness ≥ 0.45 **and** colour diversity ≤ 0.06 |
| `MaxConcurrentInferences`, `OnnxIntraOpThreads`, `FaceDetectorPoolSize` | | CPU / concurrency limits |

Every decision is logged with all scores, so thresholds can be tuned on your own images.

## 6. API

`POST /api/profile/validate`. JPG/JPEG/PNG/WEBP, max 10 MB **after** base64 decoding. The real format is detected from the image bytes; file names, extensions and MIME types are ignored.

**Main input: JSON with a base64 image** (`Content-Type: application/json`)

```json
{ "image": "/9j/4AAQSkZJRgABAQ..." }
```

A data-URI prefix is also accepted (`"image": "data:image/jpeg;base64,/9j/4AAQ..."`), whitespace/line breaks inside the base64 are ignored, and `"file"` works as an alias of `"image"`.

curl (Windows, PowerShell; builds the JSON from a file):
```powershell
$b64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes("C:\photos\me.jpg"))
Set-Content -Path body.json -Value ('{"image":"' + $b64 + '"}') -NoNewline -Encoding ASCII
curl.exe -k -X POST https://localhost:44380/api/profile/validate -H "Content-Type: application/json" --data-binary "@body.json"
```

PowerShell only:
```powershell
$b64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes("C:\photos\me.jpg"))
Invoke-RestMethod -Method Post -Uri https://localhost:44380/api/profile/validate -ContentType "application/json" -Body (@{ image = $b64 } | ConvertTo-Json)
```

C# client:
```csharp
var json = JsonConvert.SerializeObject(new { image = Convert.ToBase64String(File.ReadAllBytes(path)) });
var response = await httpClient.PostAsync("https://localhost:44380/api/profile/validate",
    new StringContent(json, Encoding.UTF8, "application/json"));
```

Postman: import `postman/ProfileValidation.postman_collection.json`, open *Validate profile picture (base64 JSON)*, paste your base64 string into the `image` value of the raw JSON body, Send.

**Also supported: multipart/form-data**, field `file` (request *Validate profile picture (multipart)* in the collection):
```
curl -k -F "file=@C:\photos\me.jpg" https://localhost:44380/api/profile/validate
```

The test page at `https://localhost:44380/` sends the chosen file as base64 JSON.

| Case | HTTP | Body |
|---|---|---|
| Accepted | 200 | `{"valid":true,"nsfwDetected":false,"faceDetected":true,"message":"Profile picture accepted"}` |
| Explicit | 200 | `{"valid":false,"nsfwDetected":true,"faceDetected":false,"message":"Explicit content is not allowed"}` |
| No real face | 200 | `{"valid":false,"nsfwDetected":false,"faceDetected":false,"message":"No actual human face detected"}` |
| Borderline NSFW | 200 | `{"valid":false,"nsfwDetected":false,"faceDetected":true,"message":"Profile picture has been flagged for manual review","requiresManualReview":true}` |
| Not an image / corrupt / bomb / bad base64 / bad JSON / missing `image` or `file` | 400 | `{"valid":false,"nsfwDetected":false,"faceDetected":false,"message":"Invalid image"}` |
| Over 10 MB | 413 | `{"valid":false,...,"message":"Image exceeds the maximum size of 10 MB"}` |
| Model missing / inference error | 503 | `{"valid":false,...,"message":"Image could not be verified right now. Please try again later."}` |

### Samples

`samples/` has ready-made requests with the base64 already inside:

| File | What |
|---|---|
| `face.jpg`, `face.base64.txt` | 96×96 head-and-shoulders crop of OpenCV's "lena" test image, and its raw base64 |
| `face.json`, `face-datauri.json` | `{"image": ...}` bodies (plain base64 / with `data:image/jpeg;base64,` prefix): accepted |
| `no-face.jpg`, `no-face.json` | OpenCV "fruits" test image: "No actual human face detected" |
| `face-curl.txt` | one complete cURL (bash / Postman *Import → Raw text*) |
| `face-curl-windows.txt` | the same command for Windows `cmd.exe` |
| `run-samples.bat` | posts all three JSON bodies; optional argument = base URL |

```
curl.exe -k -X POST https://localhost:44380/api/profile/validate -H "Content-Type: application/json" --data-binary "@samples\face.json"
```

Note: the sample face scores about 0.90 with YuNet (head turned), right at `FaceScoreThreshold`. Test with your own photos and lower the threshold (e.g. 0.80) if good photos are rejected.

## 7. How it works

1. **Content check** (`ImageInspector`): magic bytes must be JPEG, PNG or WEBP; width/height are parsed from the header (JPEG SOF, PNG IHDR, WEBP VP8/VP8L/VP8X) and checked against the pixel limits before any decoding. After decoding, the decoded size must match the header.
2. **NSFW** (`NsfwDetectionService`): exactly NudeNet's preprocessing (letterbox to S×S with black padding right/bottom, RGB, /255, NCHW), one shared `InferenceSession` (thread-safe), output `[1,22,N]` decoded into the max score per label. Inference errors → 503, never "safe". Explicit → stop; face detection does not run.
3. **Face** (`FaceDetectionService`): YuNet on the image (downscaled to ≤ 960 px and padded to 960×960, because OpenCvSharp 4.14 fixes YuNet's input size at creation), then each face must pass score, size, landmark geometry (eyes above nose above mouth, plausible spacing) and the texture check. `FaceDetectorYN` is not thread-safe, so a fixed pool of detectors is shared.
4. **Accept** if at least one face passes, unless step 2 was borderline (then manual review).

## 8. Known limitations (honest)

- NudeNet detects exposed body parts. It does not understand sexual acts where nothing listed is exposed, and like any model it has false positives/negatives. Keep the review threshold and use the log to tune it.
- No face detector can perfectly tell a photo from a very realistic painting, CGI render or a photo of a printed photo/screen. YuNet (trained on real photos) did not detect any face in the simple drawings tested so far, and the landmark and flat-shading checks are a second filter for drawings it does detect. The flat-shading thresholds have not yet been tuned on real cartoon or anime images, and highly realistic illustrations may pass. Test with your own samples and adjust the thresholds from the log. If that matters, add a dedicated photo-vs-illustration classifier as a third step.
- The small 320n model can flag large flat skin-coloured drawings as explicit (seen in testing: an emoji-style face scored BUTTOCKS_EXPOSED 0.55). 640m is more accurate.
- `MinFaceSizePx=40` rejects faces smaller than 40 px (e.g. a distant face in a 548×342 photo). Lower it if you accept small or group photos.
- `nudenet` is AGPL-3.0 licensed code; the model weights are distributed with it. Check the licence fits your use. YuNet is MIT licensed.
