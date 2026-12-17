---
type: fix
section: Discover
---
Fixed how library reading signals feed recommendations:

- Series marked Dropped no longer steer recommendations as positive seeds. They only push down similar titles if also rated 4 or under or thumbed down.
- Series marked Completed count as read for recommendations, taste profiles and reader cohorts even when no chapter files are on disk.
- Chapters marked read in bulk no longer count as freshly read or take over "Based on your recent activity", and Dropped and On hold series stay out of that rail.
- On multi-user instances, series you have not personally added, read, rated, liked or set a status on no longer seed your recommendations.
- Changing or importing a series's rating or reading status updates your recommendation seeds right away instead of waiting for the short cache to expire.
