# Features

## Highlights

- **Automatic monitoring.** Maki checks its sources on a schedule, maps each series to every
  source that carries it, and downloads new chapters from your preferred one on the next check.
- **Reader with progress sync.** Paged, double-page, or continuous scroll. Progress is merged
  with Kavita and sent to AniList, MyAnimeList, Kitsu, MangaBaka, and MangaUpdates. Pages read
  over OPDS in Panels, Chunky, KOReader, or Mihon count as read too, and KOReader's progress
  sync brings back chapters read offline on the device.
- **Recommendations.** Local ONNX embeddings over the MangaBaka catalog find titles similar to
  what is already in your library, using more than shared genre tags. The Browse tab adds genre
  rails, side interests, **Readers like you**, and a **Your Taste** view of how your reading has
  shifted.
- **Local metadata.** A local copy of the [MangaBaka](https://mangabaka.org) database gives
  instant search with no API rate limits, and links each series to its MyAnimeList, AniList,
  MangaUpdates, and Kitsu IDs. It is required: Maki downloads it on first start and opens once
  it is installed. Until then the reader still opens chapters already on disk, and admins can
  reach Settings and Health.
- **Torrents alongside scrapers.** Search releases through Prowlarr or Jackett and send them to
  qBittorrent, Transmission or Deluge. Maki imports each one when it finishes, repacking anything
  that is not already CBZ.
- **Install it, read offline.** Maki installs to a phone or desktop home screen, keeps saved
  chapters on the device and sends push notifications for new chapters.
- **Built for a household.** Per-user history, preferences, tracker accounts, and library access
  over one shared set of files. It also supports two-factor authentication, API keys, and OpenID
  Connect single sign-on.
- **You own the files.** Everything lands on disk as plain CBZ + ComicInfo.xml, so nothing is
  locked in Maki's database. Any CBZ reader, including Kavita, can use the same folder.

## Reading

- **Built-in reader.** Paged, double-page, 1:1 (original size), and continuous-scroll modes.
  Progress is tracked and merged with Kavita so nothing double-counts. A read meter shows how far
  through the series you are, and time-remaining estimates are based on comparable chapters.
  Wide pages in single-page mode can be shown whole, split into two halves in reading order, or
  rotated. Double-page mode reads where the printed two-page spreads fall and pairs the pages before
  them to match; where it guesses wrong, **Shift page pairs by one** (shortcut S) moves the pairs.
  **Crop borders** (shortcut C) trims plain white or black margins. Chapters with very
  tall pages open in continuous mode on their own. There the next chapter follows below the last
  page. In continuous mode a tap on the bottom or top third of the
  screen (or Space, Page Down, Page Up) moves about a screen at a time, and **Auto-scroll**
  (shortcut A, speed with [ and ]) scrolls on its own, pausing while a finger is down or the
  toolbar is up. The page bar has one segment per page, lit up to the page
  on screen; hovering a segment shows that page's thumbnail, and clicking or dragging jumps to it.
- **An ending, and reading again.** A completed series you have read to the end shows the time it
  took and names up to three series to go on with. **Read again** starts a second reading that Home,
  the reader, Komga and OPDS apps follow, without losing a read mark.
- **Reading profiles.** Per-user defaults for page fit, direction, and mode by series type, with
  per-series overrides on top.
- **Home.** Opens on one large card for the series you read last, with the rest of **Continue
  reading** in a **Next up** tray under it, and a **Your last five weeks** card with reading days,
  streak and goal progress. Continue reading lists every series with something left to read, most
  recently read first, whether you stopped part-way through a chapter or between two.
  **Next up** can show only what you have nearly caught up with or left a while ago, and put the
  second group on hold in one press. **Recently added**, **You might like** and the other rails follow. Every part can be reordered or switched off per user in the layout editor.
- **Scrobbling.** Sends read progress to AniList, MyAnimeList, Kitsu, MangaBaka, and
  MangaUpdates, whether the reading happened in Maki, over OPDS, in KOReader, or in Kavita. Your lists on those trackers can also be
  imported into the library from Settings.
- **Mihon backup import.** Upload a Mihon backup (`.tachibk` or `.proto.gz`) on the Import page
  to add its library. Entries are matched by tracker ids, then by title, with a review table for
  fixes. Categories become tags and read chapters are marked read.
- **Anime tie-in.** For a series with an anime adaptation, Maki can start you at the chapter where
  the anime ended. Home shows the season, that chapter and how far into the manga it is.
- **OPDS server.** OPDS 1.2 with page streaming (OPDS-PSE), so Panels, Chunky, KOReader, and
  Mihon read straight from Maki. Off by default. Each user's feed URL carries its own rotatable
  token, and pages streamed this way count as read.
- **KOReader sync.** Maki is a KOReader sync server: chapters downloaded to KOReader
  report the page you reached, even when read offline, and KOReader picks up where you stopped in
  Maki. Signs in with the OPDS token. See [KOReader](koreader.md).
- **Komga-compatible API.** Apps that only connect to a Komga server, like the Mihon Komga
  extension and Tachimanga, can use Maki instead. Point them at `http://your-host:8990/komga` and
  use your OPDS token as the API key (or as the password, with any username). Reading progress
  syncs both ways, including through Mihon's Komga tracker. A client that cannot decode a page's
  format (an AVIF or WebP page) can ask for it as JPEG or PNG, as it would from Komga. Off by
  default, switched on in the OPDS settings.
- **Install as an app and read offline.** Maki installs to a phone or desktop home screen. Save
  chapters or whole series to the device, or let it keep the next few unread chapters of what
  you're reading. Library and series pages you have visited still open offline, and progress read
  offline syncs when the connection returns. Push notifications can announce new chapters. See
  [Offline reading](offline-reading.md).

## Enhance

Enhance sharpens soft, low-resolution pages in the built-in reader, which helps most on a large
screen. It is off until a reader turns it on. Library files are never modified.

- **Two tiers, one setting.** Browser methods (**Light**, **Balanced**, **Strong**) run Anime4K
  shaders on the reader's own device. They are always available and need WebGL2. Server methods
  (**Maki 2x**, **Maki 2x Pro**, **SPAN-S**, **Real-ESRGAN**) run ONNX models on the Maki server and
  appear in the Method list, under "On the server", once an admin has enabled them. Maki 2x is Maki's
  fast model, trained to look like Real-ESRGAN at well under half its cost per page; Maki 2x Pro is
  Maki's highest quality bundled model, using separate black-and-white and colour weights automatically;
  SPAN-S is IllustrationJaNai's sharp model; Real-ESRGAN is animevideov3, with crisp line art (it
  flattens screentone). Maki 2x is the default method on CPU and integrated graphics, while server
  upscaling setup recommends Maki 2x Pro on a discrete GPU (falling back to Maki 2x if pages ever run
  on the CPU). A reader who never picked a method gets the server's default whenever it is offered
  (Balanced otherwise). The settings page marks each server model's speed and quality. A greyscale
  page stays greyscale whichever method draws it.
- **Turning it on.** In the reader toolbar's settings popover, set **Enhance** to Off, Auto or
  Always and pick a **Method**. The same two fields are in reading profiles and in per-series
  overrides, so they follow the usual order: series override, pinned profile, type profile, your
  default. **Auto** enhances a page when it is shown at least 1.2 times larger than its
  source, so a small window stays plain and a large monitor does not. It also enhances a page that
  looks blurry where it is shown: the reader scores each page's sharpness on a grid of small tiles
  at the size it is displayed (never above its own resolution), so a soft scan or an upscaled
  aggregator copy gets enhanced while clean screentone, and a large slightly soft file that looks
  sharp once scaled down, do not.
- **Skipping by quality.** **Don't enhance** lists quality tiers whose chapters are always shown as
  they are, whatever Enhance says. It starts with Volume, since a digital volume is already clean.
- **Hold to compare.** Hold **H** or the toolbar's compare button to see the original page, and
  let go to return to the enhanced one.
- **Server progress.** While a server method is still working on the page on screen, the fallback
  shows and a thin line runs along the bottom edge of the screen. **Upscale progress** in the
  Enhance settings swaps the line for a labelled pill (Detailed) or hides it (Hidden). With the
  bars up, the compare button spins and says whether the page is waiting, upscaling or loading,
  whatever that setting says. The page bar marks the pages ahead that are already upscaled in
  light grey, like the buffered part of a video, and pulses the ones being upscaled.
- **Working ahead.** Paged mode enhances the pages in the preload window. Continuous mode sizes its
  range by pixels instead of pages, so a chapter of many short slices is enhanced well down the
  strip and one of a few very tall slices only a page or two ahead, within what the device can hold.
- **Whole chapter.** With a server method, the **Whole chapter** switch keeps the server going
  through every page of the open chapter, not just the window: pages ahead first, then the ones
  behind. A run of quick pages then finds the server already past them. It then carries on through
  every page of the next chapter, unless that chapter's quality tier is one your skip list names.
  Leaving the chapter or closing the reader cancels what is left. On Auto it applies while the pages
  on screen are wanted.
- **Fallbacks.** A server method shows a browser method on this device while its page is not ready,
  **Balanced** unless you pick **Light**, **Strong** or **None** (the plain page) under "While the
  server works" in the reader settings, or "Fallback" in a reading profile. It stays on for good
  when the reader is offline, the admin tier is off or the model is not downloaded. A device
  without WebGL2 shows plain pages and the browser methods read "Not supported on this device".
- **Server upscaling (admins).** Settings, Library, **Server upscaling** has the on switch, the
  list of models readers may use, **Threads**, the cache cap (1 GB by default), **Clear cache**
  and **Test speed**, which times one built-in sample page. Maki 2x ships with Maki, so it works
  offline and cannot be deleted. Maki downloads the others on first use from a Maki
  GitHub release and checks their SHA-256. Shipping them does not turn server upscaling on; that
  stays the admin's choice. Some are licensed for
  non-commercial use only; the per-model licences are in
  [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md). A page takes seconds of server CPU, a
  few times longer on a NAS, so the queue is capped per reader and shared fairly between readers.
  Upscaled colour pages are saved as JPEG XL, which keeps dark gradients smooth and files smaller;
  browsers that cannot show it (Edge) get the same page as WebP, and **JPEG XL for colour pages**
  turns it off. Grey pages are always WebP.
- **Prepare chapters ahead (admins).** Under Server upscaling, **Prepare chapters ahead** has the
  server upscale the next chapter of each series a reader set to Reading and read recently, while
  nobody is reading. A series counts only when its reader settings have Enhance on **Always** with
  a server method; Auto depends on the screen and is left out. It starts at the page the reader
  stopped at and takes the most recently read series first (14 days, 8 series per reader and 1
  chapter each by default). Prepared pages have their own space (4 GB by default) on top of the
  cache size and stay until the chapter is read. Readers always come first: a prepared page being
  made stops as soon as someone opens a page, and goes back to the front of the list. Anyone who
  can edit a series can override it under Automation, **Prepare ahead**, in the series page's menu:
  **Follow Settings**, **Off**, or a number of chapters to keep ready (1 to 20). It applies to every
  reader of that series. A series with its own number is prepared however long ago it was read, is
  planned before the others, and does not use up one of the series slots.
- **Privacy.** Nothing leaves your server or your device. Upscaled pages are a disposable cache
  under the config folder, oldest-used dropped first, and they can be cleared at any time.

## Discover

- **Recommendations.** Local ONNX embeddings over the MangaBaka dump find titles similar to your
  library. Seed them from your whole library or from specific titles, and filter by year, rating,
  type, status, genre, chapter count, content rating, and popularity.
- **Browse.** The Browse tab has catalog and genre rails, recent-reading picks, side interests,
  and **Readers like you**. **Your Taste** shows reading behavior, grouped interests,
  and how your taste has moved. **Show all** opens the full list of a rail. Detail cards show
  categorized tags, alternate titles, creators, per-source ratings, and reviews from MyAnimeList and AniList, plus Kitsu reactions.
- **Metadata.** One MangaBaka search identifies a series and brings along its MyAnimeList,
  AniList, MangaUpdates, and Kitsu IDs. The local
  [MangaBaka dump](https://mangabaka.org/data/database) (nightly snapshot, about a 350 MB
  download and 3.5 GB on disk) answers every metadata lookup, so search and library imports are
  instant. A series MangaBaka added after the latest snapshot shows up with the next one. MangaBaka-original data is
  [CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/).

## Stats

- **History.** Reading, Rhythm, Taste, Habits and Library tabs built from an append-only history of
  reading and downloads: per-series read counts, a reading diary, activity over time, and so on.
- **Progress.** Levels, streaks, achievements, and reading time, with a Reader track (yours) and a
  Library track (the whole instance). Series marked Full incognito stay out of it until you
  switch them to Off or No scrobble.

## Library and downloads

- **Monitoring.** Chapter lists refresh on a schedule and new chapters are queued automatically.
  Whole-series monitor modes decide what gets queued, and a per-chapter **Wanted** toggle keeps
  individual chapters or specials out.
- **Release-aware refresh.** Series that released recently are checked every 30 minutes, quieter
  ones every 2 hours, 6 hours or once a day, and a new chapter puts a series back on the fast
  schedule. Turn off **Check quiet series less often** in Settings, Downloads to check everything
  every 30 minutes.
- **Upcoming.** The Upcoming tab in Activity shows each series' likely next chapter on a
  five-week grid, as a span with a confidence rather than a date. Release times a source
  announces (MANGA Plus) are shown on the day, and Maki checks again just after them. The series
  page shows the same estimate and when the next check is due.
- **Automatic source matching.** Adding a series returns instantly; matching runs in the background
  and can be re-run or fixed by hand. Sources are drag-ordered by preference and can be disabled
  globally, and the series page can compare linked sources side by side on sampled page quality.
  A single chapter can also be re-fetched from whichever linked source has the better copy.
- **Torrents.** Search releases through Prowlarr or Jackett, grab them with qBittorrent,
  Transmission or Deluge, and auto-import on completion. A release whose title names a related
  work (a spin-off or sequel) better than the series itself is rejected. Files are hardlinked into the library where possible, and torrents share the queue
  with scraper downloads. Anything that is not already CBZ is converted on the way in: `.zip` is
  placed unchanged (a CBZ is a zip), `.cbr`/`.rar`/`.7z`/`.tar` are repacked, and a folder of
  loose images becomes one CBZ per folder. A PDF is the one exception: it is kept as it is and
  read in place. Manual library import converts files the same way and leaves your originals in
  place.
- **Output.** The default layout is `{Series}/{Series} Vol.X Ch.Y.cbz`, with configurable folder
  and file naming. ComicInfo.xml carries series, chapter number, volume, authors, genres,
  language, and reading direction. Files are written atomically, so a reader never sees a
  half-written CBZ. Maki can also write a `cover.jpg` into each series folder for readers that
  look for one.
- **Page conversion.** Off by default (Settings, Library, Page conversion). Pick WebP, AVIF or
  JPEG XL and a quality, and new downloads are stored with their JPEG pages in that format and
  their PNG pages as lossless WebP. Black-and-white and colour pages can each have their own format
  and quality, checked page by page, and rules (by kind of release, source, page format, series type
  or tag, bits per pixel or file size) give matching files their own targets or skip them. The setup
  page shows each target on your own pages of that kind and estimates what the library would end
  up at. A download is placed as it arrived and converted afterwards by a background
  queue, so downloading never waits on an encode; torrent imports join the same queue. A chapter
  someone is reading is swapped once nobody has asked for one of its pages for ten minutes. A
  pausable library pass converts the files already on disk, one at a time, and shows what it saved. Several pages of a file are encoded at once; the card sets how many (by
  default half the cores, at most 4). A page or file that would not come out at least 5% smaller is kept as it
  was, and so are WebP and AVIF pages, animations, pages under 16 KB and pages over 16,383 pixels
  on a side. Files hardlinked to a torrent client's copy are skipped. A downloaded chapter keeps no
  original, since the source still has it; other originals wait in the upgrade trash (`.maki-trash/<series id>/conv-*`) for the trash retention period, and the pass pauses
  itself rather than leave less than 1 GB free. WebP opens in every reader Maki works with
  (browsers, Kavita, Komga, KOReader, Mihon, Panels); AVIF does not open in KOReader or on iOS
  before 16. JPEG XL pages are served as they are only to browsers that support them; other
  browsers, OPDS, Komga and KOReader get WebP made on the fly, but a downloaded CBZ keeps its
  JPEG XL pages. Upgrades, source quality estimates and the quality shown on the
  series page keep judging a converted chapter by the size and format it was downloaded in, so
  converting never makes a copy look like a worse release.
- **Multilingual libraries.** A series' link to a source can hold several languages, each with
  its own chapter rows and files, with the language recorded in ComicInfo.xml. Per-user
  title-language preferences pick the display title without renaming anything on disk.
- **Library view.** Grid, list or table view with density options, and shelves above the covers for
  each reading status and saved filter. Shows download state, read badges,
  and monitor status. Filter by source, chapter count, or user tag, save filters, and set Wanted
  in bulk. Per-series incognito keeps a title out of trackers, and at the Full level out of
  stats too, without hiding it.
- **Activity queue.** Updates live over SignalR with per-page progress. You can retry or remove
  items and review downloads that need a decision, for example an import that would replace
  existing chapter files. Failed downloads stand together by cause with the step that helps.
- **Needs you.** Activity, Import, Scrobble, Health and Notifications start with what is stuck, why,
  and the button that fixes it. Each person only sees what they can do something about.
- **Library health.** Admins can index and verify archives, and find missing, unreadable,
  duplicate, or suspicious files. Repeated findings of one kind fold into one row with
  **Hide**, which keeps a problem out of the counts until it gets worse, for a week or for good. A checked replacement
  for a missing file goes into the library by itself. Deletions wait for your review, and so does a
  replacement when the old file is there or a reader has a bookmark, a page note or an open page in the
  chapter. Unlinked CBZs can be imported.

## Administration

- **Multi-user.** Per-user history, preferences, and tracker accounts over one shared library,
  with per-root-folder access grants. While only one account is enabled, single-user mode hides
  requests, leaderboards and the other multi-user parts. See [Multiple readers](multiple-readers.md).
- **Security.** Two-factor authentication, per-user API keys, HTTPS enforcement, trusted proxies,
  lockout, and OpenID Connect single sign-on. See
  [Exposing Maki to the internet](exposing-to-the-internet.md).
- **Backup & restore.** One-click zip of database and settings, plus an automatic safety backup
  before every schema migration. See [Backup & restore](backup-restore.md).
- **Notifications.** Outbound events (new chapters, download results, health warnings, and more)
  go to Discord, Telegram, Slack, Notifiarr, ntfy, Gotify, Pushover, Apprise, or a plain webhook.
  Connections can be scoped to user tags so each person only hears about their own series. Each
  user picks which events show in the bell and which push to their devices.
- **Interface.** Eleven UI languages. Eight accent colours (Blush by default) and nine
  backgrounds, among them Cover tint, which takes the colour of the cover on screen, OLED black
  and the light Paper. The sidebar can collapse into a slim header, and page transitions can be
  turned off or sped up under Settings, Preferences, Motion. The sign-in page can show a blurred
  mosaic of Safe-rated covers.
- **REST API.** Available at `/api/v1` with `X-Api-Key` auth. Swagger is served at `/swagger`
  when running in the Development environment.
