---
type: fix
section: Library
---
Fixed two MangaBaka database problems.

- When MangaBaka merges a series into another entry, its reading stats stay together, and a series already on the new entry keeps it to itself.
- The database download checks for 6 GB of free space first, instead of filling the disk and trying again every few hours.
