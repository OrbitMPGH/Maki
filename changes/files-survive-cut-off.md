---
type: fix
section: Library
---
Fixed files getting lost when Maki or a network share stopped at a bad moment. Moving a series to another root folder keeps its files when the share reports an error after the move, a new download keeps the old file until everything is saved, and an upgrade or page conversion that was cut off puts the original it keeps back, when Maki starts or once the share is back. The same goes for a series move, a rename, a reverted upgrade, an undone page conversion and an import that moves files: either everything is saved, or the files go back where they were.
