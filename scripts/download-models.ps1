<#
  Downloads the two pretrained ONNX models into ProfileVerificationApi\App_Data\Models.
  Run from the solution folder:  powershell -ExecutionPolicy Bypass -File scripts\download-models.ps1
  Add -Large to also download NudeNet 640m.onnx (more accurate, slower; set NsfwInputSize=640 to use it).
#>
param([switch]$Large)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$dest = Join-Path $PSScriptRoot '..\ProfileVerificationApi\App_Data\Models'
New-Item -ItemType Directory -Force -Path $dest | Out-Null

$models = @(
  @{ Name = '320n.onnx';
     Urls = @('https://github.com/notAI-tech/NudeNet/releases/download/v3.4-weights/320n.onnx',
              'https://api.github.com/repos/notAI-tech/NudeNet/releases/assets/176831997') },
  @{ Name = 'face_detection_yunet_2023mar.onnx';
     Urls = @('https://huggingface.co/opencv/face_detection_yunet/resolve/main/face_detection_yunet_2023mar.onnx',
              'https://media.githubusercontent.com/media/opencv/opencv_zoo/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx') }
)
if ($Large) {
  $models += @{ Name = '640m.onnx';
                Urls = @('https://github.com/notAI-tech/NudeNet/releases/download/v3.4-weights/640m.onnx',
                         'https://api.github.com/repos/notAI-tech/NudeNet/releases/assets/176832019') }
}

foreach ($m in $models) {
  $out = Join-Path $dest $m.Name
  $ok = $false
  foreach ($url in $m.Urls) {
    try {
      Write-Host "Downloading $($m.Name) from $url"
      Invoke-WebRequest -Uri $url -OutFile $out -UseBasicParsing -Headers @{ Accept = 'application/octet-stream' }
      $size = (Get-Item $out).Length
      if ($size -lt 100KB) { throw "file is only $size bytes (Git LFS pointer or error page)" }
      $ok = $true
      break
    } catch {
      Write-Warning "  failed: $($_.Exception.Message)"
    }
  }
  if (-not $ok) { throw "Could not download $($m.Name). Download it manually (see README) into $dest" }
  $hash = (Get-FileHash $out -Algorithm SHA256).Hash.ToLower()
  Write-Host ("  OK  {0:N0} bytes  sha256={1}" -f (Get-Item $out).Length, $hash)
}

Write-Host ""
Write-Host "Done. Optional: paste the sha256 values above into ProfileValidation:NsfwModelSha256 / FaceModelSha256 in Web.config to pin them."
