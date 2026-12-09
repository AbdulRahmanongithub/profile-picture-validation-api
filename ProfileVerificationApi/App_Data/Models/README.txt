Put the two ONNX models here (run scripts\download-models.ps1 from the solution folder):

  320n.onnx                          NudeNet v3 NSFW detector (or 640m.onnx, then set NsfwInputSize=640)
  face_detection_yunet_2023mar.onnx  OpenCV YuNet face detector

The API refuses every upload (HTTP 503) until both files are present and load correctly.
