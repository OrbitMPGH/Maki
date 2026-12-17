---
type: fix
section: Library
---
Fixed library import, relink and rename problems that could move or lose files:

- Importing could offer, and move, folders that belong to another library folder nested inside the one being scanned. Adding the same folder twice as a library folder is refused.
- An import cut off by a closed tab or a proxy timeout no longer stops partway through a folder, and a merge that cannot move one file leaves it behind instead of stopping with nothing to undo.
- Undoing an import into an existing series removes the chapters its files created, and archives the series again if the import had restored it.
- A small damaged or malicious archive can no longer fill the library disk while it is repacked.
- Files a relink removes as superseded now go to the recycle bin, and Relink files says so.
- Renaming a series can no longer give it another series' folder. When a rename is refused, Rename files says why in the dialog instead of a passing notice.
- Applying release groups from credit pages no longer leaves renamed files pointing at their old names when the page is closed partway through.
- Stopping "Update ComicInfo" partway no longer makes Health report the rewritten files as changed.
