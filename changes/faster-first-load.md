---
type: improvement
section: System
---
Maki opens and loads pages faster:

- The first page downloads less. Styles and translations for other pages, the Discover detail card, the search palette and the setup guide load the first time they are needed.
- Startup and the first page's data arrive in one request that starts before the app has finished loading, the fonts it needs load up front, and Home, Library, Discover and series pages no longer pause to re-measure their layout as they first appear.
- Series pages no longer download the full chapter list until you open the Chapters tab.
- Other pages load when you point at or focus a link to them. Once Maki is idle it fetches the series page, Discover and the reader ahead, then Activity, Stats, Settings and Health.
- Discover draws cover placeholders faster and only builds the rows of long lists that are on screen, and long chapters scroll and turn pages more smoothly in the reader.
