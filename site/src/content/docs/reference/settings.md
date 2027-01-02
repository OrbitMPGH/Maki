---
title: Settings, tab by tab
description: What each Settings tab holds, which settings only admins see, and how to find or link straight to one.
---

Use this page to find where a setting lives.

- Open Settings from the sidebar or at `/settings`. On a phone it opens on a list of its parts, each
  with a line about what is in it.
- **Find a setting** at the top searches every setting you may change, and you can change it right in
  the results. `/` goes to it.
- On a wide window the sections of the open tab are listed at the side.
- A row says what is set now. A row with an arrow opens the rest, in place or as a page of its own.
- A switch or a choice saves at once and offers **Undo** beside it. Typed values wait for **Save**, and
  so does what can delete or move files or lock you out, such as **Require HTTPS**. The heading names
  what isn't saved.
- The open tab is in the URL, for example `/settings?tab=downloads`. Link a single setting with `s` and
  its id, for example `/settings?s=sign-in`. The search window (`Ctrl` + `K`) finds them too.
- After an upgrade, a **New** tab lists the settings added since the version you upgraded from, each
  linked to where it normally lives, and those settings carry a **New** pill on their usual tab. Both
  stay until the next upgrade, and a fresh install doesn't show them.
- **Admin** settings change the server. Accounts without the permission a setting needs don't see it.

## Account

| Setting | Who sees it | What it holds |
|---|---|---|
| Sign-in | Everyone | Password, active sessions and sign out, two-factor authentication, linking single sign-on. |
| API keys | Everyone | Creating and revoking the keys used for the REST API. See [API keys and the OpenAPI spec](/Maki/reference/api/). |

## Preferences

| Section | Setting | Who sees it | What it holds |
|---|---|---|---|
| Look | Appearance | Everyone | Theme (light, dark or match the system), the ground of light and dark, accent colour, and motion (page transitions, moving covers and faster animations, which stay off when the device asks for reduced motion). Saved on this device. |
| Covers and pages | Maki opens on, Home page, Discover page | Everyone | The start page, whether Home is on, and the sections of Home and Discover, their order and layout. |
| Covers and pages | Reading progress on covers | Everyone | Whether a cover shows reading progress on its ring or its bar. |
| Covers and pages | Series page | Everyone | Related-series rails on a series page, and using the full window width. |
| Language and content | Interface language | Everyone | The language of Maki itself. |
| Language and content | Series titles | Everyone | Which form of series titles to show, such as romaji, native or original. |
| Language and content | Content rating | Everyone with the `ChangeContentRating` permission | Which content ratings you see. |
| Notifications | Tell me about, Popup in Maki, Events | Everyone | In-app notifications, including new chapters, achievements, new sequels and spin-offs of series you read, Discover Weekly, and a Rewind that is ready. |
| Notifications | Push to this device | Everyone | Whether this device receives push notifications. |
| Accessibility | Accessibility | Everyone | Text size, high contrast, colour-blind palettes, larger controls, underlined links, a more readable font, text spacing, reduced transparency and how long popups stay. Saved on this device. |

## Reading

| Section | Setting | Who sees it | What it holds |
|---|---|---|---|
| Reader profiles | Reader profiles | Everyone | Reading direction, page fit, tap zone layout, page background, auto next chapter, skip recaps, hide credit pages, progress rail, Enhance, and profiles by series type. |
| Reader profiles | Keyboard shortcuts | Everyone | The reader's keys and the search shortcut. |
| Goals and progress | Progress & achievements | Everyone | Achievements, levels, streak and reading goal, leaderboard, time zone. |
| Rating and status | Ask how a series is going | Everyone | Never, now and then while you read, or also at the end of each volume. |
| Rating and status | Scores | Everyone | Whole numbers or one decimal, and the categories used by Break it down. |
| Rating and status | When I stop reading a series | Everyone | Optional rules that put a series on hold, or drop it, after a number of days without reading. |
| Reading elsewhere | Reading apps (OPDS) | Permission `UseOpds` | Your feed URL and token for reading apps, and the Komga address. |
| Reading elsewhere | KOReader sync | Permission `UseOpds` | Syncing reading progress with KOReader. |
| Reading elsewhere | Offline on this device | Everyone | Saving series to this device for offline reading, and installing Maki as an app. |
| Reading elsewhere | Kavita read status | Everyone, only when a Kavita connection exists | Pushing read status to Kavita and importing it from Kavita. |

## Library

| Section | Setting | Who sees it | What it holds |
|---|---|---|---|
| Folders | Root folders | Admin | The library folders Maki reads, with the free space on each. A folder opens its own page: the free space to keep before downloads wait (5 GB by default), **Edit** for a path that changed, and **Remove folder**. |
| Folders | Where new series go | Admin | Which root folder a new series goes to, by type, genre, content rating, who added it or how. |
| Folders | Drop folder | Admin | A folder Maki checks every few minutes and imports matching files from. |
| Folders | File name parsing | Admin | The markers and terms Maki looks for in file names, such as volume and chapter markers. |
| Names and files | Naming | Admin | Naming templates for series folders, chapter files and chapter titles, and renaming existing files. |
| Names and files | ComicInfo & covers | Admin | Writing ComicInfo.xml into imported files, and saving a cover.jpg in each series folder. |
| Names and files | Page conversion | Admin | Converting pages to WebP, AVIF or JPEG XL to save disk space, splitting tall pages, how many pages convert at once, and the pass over the existing library. The setup has its own page at `/settings/page-conversion`. |
| Pages in the reader | Server upscaling | Admin | Whether upscaling is on, the models to download, CPU threads, JPEG XL for colour pages, the disk cache size, and Prepare chapters ahead. |
| Pages in the reader | Credit pages | Admin | Finding credit pages across the library in the background, and the release groups behind them. |
| Pages in the reader | Watermarks | Admin | Removing the logos aggregator sites stamp on pages. |
| New series | New series defaults | Admin | Defaults for new series: monitoring, skip specials, skip chapter 0, incognito. |
| New series | Auto-tag rules | Permission `ManageTags` | Tagging a new series as it is added, by genre, type, content rating, root folder or how it came in. |
| Catalogue data | Metadata database | Admin | The local MangaBaka database: its status and a refresh. |
| Catalogue data | Semantic search & recommendations | Admin | The embedding model behind semantic search and recommendations. |
| Deleted and replaced files | Recycle bin | Permission `DeleteSeries` | How long deleted files are kept (14 days by default) and restoring them. |

## Downloads

Everything on this tab is admin only.

| Section | Setting | What it holds |
|---|---|---|
| Sources | Sources | How Maki picks a source, looking for new sources, and **Whole volumes**: looking for volume releases first and downloading volumes instead of chapters. **Manage sources** holds the order, which sources are on, adult sources, and [custom sources](/Maki/guides/sources/custom-sources/) and their repositories. |
| Sources | Languages | The languages to download, and their priority. |
| Connections | FlareSolverr | The FlareSolverr address, used for Cloudflare-protected sources. |
| Connections | Madokami | The login for the [Madokami](/Maki/guides/sources/built-in-sources/#madokami) source. |
| Connections | Source proxy | One HTTP proxy and the sources that use it. |
| Connections | Indexer | The indexer connection (Prowlarr or Jackett) and its categories. |
| Connections | Download client | The torrent client (qBittorrent, Transmission or Deluge), its categories and path mapping, whether finished torrents are hardlinked, whether they are removed right after import or after seeding, the stalled torrent limit, and the declined releases list. |
| Queue | Speed and retries | Chapters downloaded at once, retries, and the time before giving up on a chapter. |
| Queue | What is queued by itself | How many chapters an automatic download may queue, the stray chapter limit, and checking quiet series less often. |
| Queue | Smart download | When Smart fetches more, and how much. |
| Queue | Clean up read chapters | Automatic deletion of read chapters, with a retention period. |
| Quality and upgrades | Upgrade scan | The daily scan, the default profile, the schedule and limits, how long replaced files are kept, and whether incognito series and chapters you have read are skipped. |
| Quality and upgrades | Quality profiles | The cutoff score, the minimum gain and maximum loss limits, and the resolution and compression weights. |
| Quality and upgrades | Quality formats | Format scores and the conditions that match them, such as regex, minimum width and image format. |
| Quality and upgrades | Volume releases | Searching for volume packs and grabbing them, searching for chapters no source has, minimum seeders, and approving volume releases automatically. |

Each connection says **Connected**, **Failing**, **Not tested**, **Not set up** or **Not needed**, and
**Test all** tests every one that is set up, as it is saved, and names any it had to leave out.

## Integrations

| Section | Setting | Who sees it | What it holds |
|---|---|---|---|
| Reading apps | Kavita | Admin | The Kavita connection, its libraries, path mapping, and which account owns progress. |
| Reading apps | Suwayomi | Admin | The Suwayomi connection and its extension sources. See [Suwayomi](/Maki/guides/sources/suwayomi/). |
| Trackers | AniList, MyAnimeList, MangaBaka, Kitsu, MangaUpdates | Permission `UseTrackers` | The connection of each one, rating sync (including "so far" ratings), importing reading progress, and using its manga list for recommendations. |
| Trackers | Send updates | Permission `UseTrackers` | Adding unread series as plan-to-read, and the sync interval, which only admins see. |
| Trackers | Import lists | Permission `UseTrackers` | Importing series from tracker lists, with optional automatic adding. |
| Notifications | Notification connections | Admin | Outgoing notifications to Discord, webhooks, Telegram, ntfy and other services, and the events each one receives. |

## Users & security

Everything on this tab is admin only.

| Setting | What it holds |
|---|---|
| Users | Accounts, their permissions, adding users and disabling them, and single-user mode. |
| Sign-in policy | Lockout after failed attempts, and session lifetime. |
| Sign-in page | The blurred cover mosaic behind the sign-in card. |
| Single sign-on | The OpenID Connect provider: issuer, client details and automatic provisioning. |

## System

Everything on this tab is admin only.

| Section | Setting | What it holds |
|---|---|---|
| This server | | The version and how long it has been running, the free space, the last backup and server issues. |
| This server | Updates | Checking for a new Maki version, and its release notes. |
| This server | Setup guide | Going through the first setup again. |
| Backup | Backup & restore | Creating and restoring backups, scheduled backups, and how many to keep. |
| Logs | Logs | The log viewer and downloads. **What is written** holds the log level, request logging, file size and how many to keep, and the access log. |
| Network and storage | Network | The HTTPS requirement (which also sends HSTS), trusted proxies and allowing other devices on your network. |
| Network and storage | Image cache | Rebuilding the image cache and clearing cached covers. |
| Network and storage | Library health | Automatic scanning and the daily reconciliation, when it runs, and the disk and backup freshness thresholds. |
