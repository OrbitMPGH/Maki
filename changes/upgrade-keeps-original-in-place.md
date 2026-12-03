---
type: fix
section: Downloads
---
Fixed a chapter upgrade that failed halfway, for example when a network share dropped, leaving the chapter with no file and the original only in the upgrade trash, where it was deleted once the trash expired. The original now stays at its path until the new copy has replaced it. An upgrade that waited while its series moved to another root folder now lands in the new folder instead of failing.
