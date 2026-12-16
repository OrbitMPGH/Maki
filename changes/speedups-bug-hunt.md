---
type: improvement
section: Performance
---
Faster pages and less background work:

- The Last pages button on a series page and the Last pages pill on Home's Continue card show up with the page instead of a moment later, and opening a series no longer loads the pages of a closed Last pages strip.
- Opening the recommendation settings no longer leaves the whole MangaBaka dump in the system's file cache (3.3 GB on a test library), which other containers on a NAS had to give up memory for.
- Typing in the Library search, the command palette and the pickers that filter your library keeps up on a large library. While some title matches plainly, the typo-tolerant matcher no longer runs over every other title on each key.
