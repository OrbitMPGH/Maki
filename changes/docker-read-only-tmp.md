---
type: fix
section: Docker
---
Fixed uploads and archive unpacking failing in a container with `read_only: true` and no writable `/tmp`. Maki then uses a folder in its config folder. A crash also no longer leaves a large core file in the container.
