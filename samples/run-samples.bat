@echo off
rem Posts the sample base64 bodies to the API. Optional argument: base URL (default https://localhost:44380)
cd /d "%~dp0"
set "BASE=%~1"
if "%BASE%"=="" set "BASE=https://localhost:44380"
for %%F in (face.json face-datauri.json no-face.json) do (
  echo %%F
  curl.exe -k -s -X POST "%BASE%/api/profile/validate" -H "Content-Type: application/json" --data-binary "@%%F"
  echo.
  echo.
)
pause
