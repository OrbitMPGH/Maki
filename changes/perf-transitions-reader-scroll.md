---
type: improvement
section: System
---
Loading pages with many skeletons (such as Stats) no longer stalls on repeated animation sync checks. Webtoon scrolling pauses background gutter sampling until scrolling settles, long chapter lists re-measure less often while scrolling, reopening cached paged chapters skips the lingering placeholder, and Stats, Settings, Activity, and Health warm in the background once the app is idle.
