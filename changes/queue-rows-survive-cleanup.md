---
type: fix
section: Downloads
---
Fixed a download that a worker picked up just as its series was archived, one of its sources was removed or its duplicate chapters were merged, which could end in an error with the file already in the library. The download is now cancelled cleanly, and a duplicate chapter that is downloading is merged once the download finishes.
