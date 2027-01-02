---
type: fix
section: Library
---
When a network share drops off and leaves an empty folder, Health now shows the library folder as offline. It used to list every file in it as missing. Downloads and imports wait until the share is back, and nothing is written into the empty folder any more: deleting a chapter or a file while the share was away could make a later rescan remove the records of every file in it.
