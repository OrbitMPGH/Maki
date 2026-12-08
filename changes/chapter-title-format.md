---
type: feature
section: Library
issue: 325
---
Added a configurable chapter title format under Settings -> Library -> Naming (blank defaults to Automatic) for Komga, OPDS, and ComicInfo.xml, with token and fallback support and an opt-in "Replace existing chapter titles" option when refreshing ComicInfo. Also filtered bare release-group tags like `(1r0n)` from chapter titles across sync, the library UI, Komga, OPDS, and ComicInfo, and ensured manual ComicInfo refreshes skip hardlinked archives.
