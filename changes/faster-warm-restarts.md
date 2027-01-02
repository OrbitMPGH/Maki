---
type: improvement
section: Settings
---
Warm restarts finish sooner and settle at lower memory. Maki skips redundant update checks for prebuilt discovery data within 12 hours of the last check, keeps saved Discover rails across updates while the catalogue dump is unchanged, and avoids extra startup database checks when the database is already up to date.
