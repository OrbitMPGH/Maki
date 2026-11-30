---
type: feature
section: Enhance
---
Server upscaling can use a discrete Intel GPU, such as an Arc card, passed through to the container (`/dev/dri`; the Unraid template has an optional Intel GPU entry for it). An integrated Intel GPU is not used. When Intel's OpenCL driver is not installed already, the first time the GPU would be used Maki downloads Intel's GPU runtime from Intel's releases on GitHub (about 110 MB, about 430 MB in the config folder). It then checks the GPU's output against the CPU's on your server, and checks each new page size once before its pages go to the GPU. Until then, and whenever the GPU fails, pages run on the CPU as before.
