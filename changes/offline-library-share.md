---
type: fix
section: Library
---
Fixed read file cleanup and series renames acting on a library share that was not mounted. Cleanup no longer marks those chapters as removed, and a rename now refuses instead of pointing the files at a folder that does not exist, which made the next rescan drop them.
