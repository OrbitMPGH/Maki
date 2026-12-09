---
type: fix
section: Library
---
Fixed several file and metadata problems:
- Rewriting a file's ComicInfo no longer drops its summary when the series has none.
- Hardlinks now work for long paths on Windows.
- A page download that fails no longer leaves a temporary file behind.
- A restore no longer deletes the previous rollback copies before the new database has been checked.
- Auto-tag rules, page layouts, import list and recommendation settings with empty entries no longer cause errors.
- Tracker syncing no longer lowers progress on a tracker whose chapter total is below what you already read there.
- Japanese titles written in Latin letters are no longer picked when you asked for titles in Japanese script, even when the language carries a region.
