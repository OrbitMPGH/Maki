---
type: improvement
---
Maki uses less baseline memory on startup. Database lookups Maki has not needed for 20 minutes are let go instead of being kept for as long as Maki runs. So are the volume lists the torrent volume search reads from sources, once they are 12 hours old. Background page conversion, prepare-ahead upscaling and credit page scans pause while heavier work (such as browser scrapes, active reading upscales or catalogue builds) is running, and TopManhua chapter downloads now load pages in small batches instead of all at once. The background pass that measures library files also waits for heavier work, and no longer leaves the files it read in the system's file cache. A new backup no longer stays in that cache after it is written.
