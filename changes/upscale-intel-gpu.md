---
type: feature
section: Enhance
---
Server upscaling can use an Intel Arc GPU passed through to the container (`/dev/dri`; the Unraid template has an optional Intel GPU entry for it). The first time the GPU would be used, Maki downloads Intel's GPU runtime from Intel (about 110 MB, about 430 MB in the config folder) and checks the GPU's output against the CPU's on your server. Each new page size is checked once before its pages go to the GPU. Until then, and whenever the GPU fails, pages run on the CPU as before.
