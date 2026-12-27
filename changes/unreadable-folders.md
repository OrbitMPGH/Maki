---
type: fix
section: Library
---
Fixed one folder Maki may not read, or a series folder that is a link, stopping the health scan of the whole library folder and hiding a series from the import list. The scan now goes on and names the folder it left out. Folders a NAS keeps for itself, such as `@eaDir` and `#recycle`, are skipped.
