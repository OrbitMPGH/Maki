---
type: improvement
section: Reader
---
Server upscaling uses less memory on standard pages, tall strips and bursts of pages, and runs faster on every engine, heavy models such as Real-ESRGAN and SPAN-S included, with identical output. OpenVINO keeps its compiled models across restarts, so the first page after a restart starts sooner, and large JPEG XL pages decode faster.
