---
type: improvement
section: Enhance
---
Server upscaling can run Maki 2x on OpenVINO as well as ONNX Runtime on x64 servers. Once upscaling is on, Maki times both engines on your machine once in the background and uses whichever is faster. It only switches when OpenVINO is at least 5% faster, so a server where ONNX Runtime wins keeps working as before. The CPU engine setting under Advanced shows which engine won, can pin one of the two, and has Measure again. On a test desktop with 8 threads, the earlier Maki models ran 1.05 to 1.65 times as fast on OpenVINO, depending on the model and CPU settings.

The x64 builds are larger because they now include OpenVINO: the Docker image by about 143 MB on disk (about 46 MB more to download), the Windows install by about 69 MB (about 20 MB more to download) and the x64 Linux tarball by about 143 MB unpacked (about 45 MB more to download). The arm64 image and the arm64 Linux build are unchanged and keep using ONNX Runtime.
