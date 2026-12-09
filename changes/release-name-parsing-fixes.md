---
type: fix
section: Downloads
---
Fixed several release and file name parsing problems:
- A volume-only entry is now named "Series Vol.3" instead of being named like a one-shot.
- "第3巻 第24話" now reads as chapter 24 of volume 3.
- "(English Edition)" and "[en]" now mark a release as English, and "[En Garde]" no longer does.
- Scene groups with a hyphen in the name, such as "Danke-Empire", are now recognised.
- Page files named "chapter_001.png" now read as chapter 1.
- Chapter and language markers in capitals now parse on systems set to Turkish.
