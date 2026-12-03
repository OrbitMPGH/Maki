---
type: feature
section: Enhance
---
Turning on server upscaling now opens a short setup. It looks for an Intel GPU, measures the server (on a GPU it installs Intel's runtime, tests the card and times a page; on a CPU it times ONNX Runtime against OpenVINO), recommends models, and turns upscaling on. A reader's page always goes first while it measures. Afterwards the card shows what pages run on and how fast, with Run setup again and an Advanced dialog for Runs on, the CPU engine, threads and JPEG XL. Running setup again keeps your threads and JPEG XL setting. A server that had upscaling on before keeps its settings and offers Run setup.

Readers who never picked an upscaling method themselves get setup's recommendation: Real-ESRGAN after a setup on a graphics card, Maki 2x otherwise. A method you picked stays. If setup ran on the CPU and an Intel GPU turns up later, admins get one notification for it.
