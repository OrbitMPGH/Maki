---
type: improvement
section: Enhance
---
Server upscaling can run Maki 2x and Maki 2x HQ on OpenVINO as well as ONNX Runtime on x64 servers. Once upscaling is on, Maki times both engines on your machine in the background, once per model, and uses whichever is faster. It only switches when OpenVINO is at least 5% faster, so a server where ONNX Runtime wins keeps working as before. On a test desktop with 8 threads, pages ran 1.05 to 1.65 times as fast on OpenVINO, depending on the model and CPU settings. Pages you already upscaled are kept.

The x64 Docker image is about 143 MB larger on disk (about 46 MB more to download) because it now includes OpenVINO. The arm64 image and the arm64 Linux build are unchanged and keep using ONNX Runtime.
