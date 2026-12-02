---
type: feature
section: Enhance
---
Server upscaling can use a discrete Intel GPU, such as an Arc card, passed through to the container (`/dev/dri`; the Unraid template has an optional Intel GPU entry for it). Automatic leaves an integrated Intel GPU alone; pick it in setup, or under Runs on in Advanced, to use it. With Runs on set to CPU, Remove deletes the downloaded runtime. When Intel's OpenCL driver is not installed already, the first time the GPU would be used Maki downloads Intel's GPU runtime from Intel's releases on GitHub (about 110 MB, about 430 MB in the config folder). It then checks the GPU's output against the CPU's on your server, once for every tile size a page can be cut into, during setup or right after the first check (about a minute per model), so pages go straight to the GPU from then on. Until then, and whenever the GPU fails, pages run on the CPU as before. Health shows a row for it: the download, the GPU in use, or why it cannot be used.
