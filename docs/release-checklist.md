# Release checklist

Manual smoke test for a release candidate. It covers what CI and code review can't: the built
image, a real browser, a fresh install, an upgrade, and the plain-HTTP LAN setup most self-hosters
run. `distribution/release.ps1` already runs the tests, the frontend build and the i18n gates, so
none of that is repeated here.

A person or an agent can work through it. Items marked **[manual]** need something an agent can't
do on its own (an authenticator app, a phone, an external account) and should be handed back to
the owner.

## Ground rules

- Test the candidate build, not a dev server. Build the image with
  `./distribution/build-local.ps1 -NoPush -Tag rc` and run that. Vite in dev mode hides bundling,
  lazy-chunk and `wwwroot` problems.
- Never point a test run at a real library or the real `%APPDATA%\Maki` config. Use a scratch
  config directory and a scratch library folder, both of which you are fine deleting afterwards.
- Every browser step is done with the devtools console open (or, for an agent,
  `read_console_messages` after each page). A red console error on any page is a failure even if
  the page looks fine.
- Run one test container at a time (the 4 GB Docker VM cannot hold several) and delete any `*-shm`
  files from the config template before starting one.
- After the run, read the Maki log in `{config}/logs/` and look at every `[ERR]` and `[WRN]` line
  written during the session. Anything that isn't explained by a deliberate failure test is a
  finding.

## Two origins

Items tagged **[both]** must pass on both origins, because browsers switch off `crypto.randomUUID`,
`crypto.subtle` and `navigator.clipboard` outside a secure context and this has shipped broken
before (issue #104, the Import button did nothing over HTTP).

| Origin | URL | `window.isSecureContext` |
|---|---|---|
| Secure | `http://localhost:8990` (or HTTPS, see below) | `true` |
| Insecure | `http://<this machine's LAN IP>:8990` | `false` |

Check `window.isSecureContext` in the console before starting each pass so you know which one you
are on. `127.0.0.1` also counts as secure, so it is not a substitute for the LAN IP.

Optional real-HTTPS pass, worth doing when anything touched auth, cookies or proxies: put a reverse
proxy in front (for example `caddy reverse-proxy --from https://localhost:8443 --to :8990`), set
`auth.requirehttps` on and `auth.trustedproxies` to the proxy, restart, and repeat section 1.

## Setup

Fixtures live in `.release-test/` (git-ignored) and are made by the scripts in
`scripts/release-test/`. Make them once, then reuse them for every run:

- `node scripts/release-test/make-import.mjs` writes `.release-test/template/import`, a root folder
  of generated series covering every import format and edge case (see section 3). It takes a couple
  of seconds and needs 7-Zip for the `.cb7`/`.7z` cases.
- `./scripts/release-test/seed-config.ps1` writes `.release-test/template/config`: the last
  released image, set up with an admin account, `/library` and `/import` as root folders, and the
  catalogue and recommendation index already downloaded. The login is in
  `.release-test/template/README.txt`. Re-seed now and then so the template stays close to the
  current release.

For each run:

1. Build the candidate: `./distribution/build-local.ps1 -NoPush -Tag rc`.
2. Start it on fresh copies of the templates:

   ```bash
   ./scripts/release-test/new-instance.ps1
   ```

   It prints the secure and insecure URLs and the run folder, which holds that run's `config`,
   `library` and `import`. The templates are never mounted, so nothing a run does carries over.
   Pass `-Fresh` for an empty config (sections 0 and 1.1), and `-Port` if 8990 is taken by a dev
   backend. Delete old folders under `.release-test/runs/` when done.
3. Pick a short, finished series on MangaDex (under ten chapters) to use as the download test.

Because the config template was made by the previous release, starting the candidate on it is
already an upgrade. Sections 0 and 1.1 need `-Fresh`; everything else runs on the template.

## 0. Boot

- [ ] **0.1** Container starts and stays up. `docker logs maki-test` shows migrations applied and no
      exception.
- [ ] **0.2** The sidebar footer shows the version being released (a `build-local.ps1` image
      shows `-nightly`, which is expected).
- [ ] **0.3** `/` loads the first-run setup page, not a blank page or a 401. Hard-refresh a deep
      link (`/library`) and it still loads.

## 1. Accounts and sign-in [both]

- [ ] **1.1** First-run setup creates the admin account and lands signed in.
- [ ] **1.2** Sign out, sign back in. A wrong password shows the generic error, not a hint about
      which part was wrong.
- [ ] **1.3** Restart the container. You are still signed in (data-protection keys persisted to
      `/config`).
- [ ] **1.4** Settings > Account: create an API key. The secret is shown once and the **Copy**
      button actually puts it on the clipboard (paste it somewhere to check).
- [ ] **1.5** The key works: `curl -H "X-Api-Key: <key>" http://localhost:8990/api/v1/series`
      returns JSON. The same call with `?apikey=<key>` instead of the header is refused.
- [ ] **1.6** **[manual]** Enable 2FA: the QR code renders, **Copy** on the shared key works, a code
      from an authenticator app is accepted, recovery codes are shown and **Copy codes** works.
      Sign out and back in with a TOTP code, then once with a recovery code.
- [ ] **1.7** Create a second, non-admin user limited to one root folder. Signed in as them: they
      see only that folder's series, `/health` redirects away, admin settings are hidden.

## 2. Add a series [both]

- [ ] **2.1** Add page: searching a title returns results with covers.
- [ ] **2.2** Add the MangaDex test series. It appears in the library straight away and source
      matching finishes in the background (series page shows at least one linked source).
- [ ] **2.3** The chapter list fills in, with numbers and titles that match the source.
- [ ] **2.4** Metadata is attached: description, genres, cover, and tracker links (MyAnimeList,
      AniList and so on) on the series page.
- [ ] **2.5** Add a second series from the Discover page instead of the Add page.

## 3. Import [both]

The fixture's pages are generated: each one shows its chapter or volume, `P n/4`, and a bar that
grows with the page number, so wrong page order is obvious in the reader.

| Folder | What it tests | Expected |
|---|---|---|
| `Dandadan (2021)` | Plain CBZs, a decimal chapter no source lists, ComicInfo.xml in Ch.1 | Ch.1, 2 and 3 link. Dandadan has no chapter 2.5 anywhere, so Ch.2.5 becomes its own chapter row built from the file |
| `Chainsaw Man` | `.zip` | 3 chapters, placed as CBZ without a repack |
| `Sousou no Frieren` | `.cbr`, romanised title | Matches Frieren, 3 chapters repacked to CBZ |
| `Blue Period` | `.cb7`, `.7z`, `.cbt`, and a 7z named `.cbz` | 4 chapters, all real CBZ afterwards |
| `Vagabond` | Folders of loose images whose page names carry chapter markers (`Vagabond v01 c001 p001.png`) | 2 volumes, built into CBZs that link to the chapters the page names mark (vol 1: chapters 1 and 2, vol 2: chapters 3 and 4) |
| `Oyasumi Punpun` | `.pdf` | 2 volumes kept as PDF, 4 pages each |
| `Spy x Family` | Ch.1 as both `.cbr` and `.cbz`, plus `.txt`/`.nfo` | 2 chapters, Ch.1 once, other files ignored |
| `Berserk` | Ch.002 is a truncated archive | Ch.001 imports, the import row lists Ch.002 as unreadable, nothing crashes |
| `ワンパンマン` | Non-ASCII folder and file names | Matches One-Punch Man, names survive the import |
| `Totally Made Up Series 9999` | No catalogue match | Offers no match and can be left out |
| `Empty Series Folder` | No comics | Skipped by the scan, so it is not listed |

- [ ] **3.1** Scan `/import` from the Import page. Every row matches the table above.
- [ ] **3.2** Import everything that matched. It finishes without errors and the series show up in
      the library with their chapters marked as on disk.
- [ ] **3.3** In the run's `import` folder, every chapter has a CBZ, non-CBZ originals are left in
      place next to the new CBZ, and unrelated files were left alone.
- [ ] **3.4** Open one chapter of each kind in the reader (a repacked one, a loose-image volume, a
      PDF). Pages are in order.

## 4. Download

- [ ] **4.1** On the test series, download a few chapters. They show up in Activity with live
      per-page progress (SignalR working), without refreshing the page. **[both]**
- [ ] **4.2** They complete. The files are at `{Series}/{Series} Vol.X Ch.Y.cbz` (or the
      configured naming) in the library folder.
- [ ] **4.3** Open one CBZ: pages are in order and `ComicInfo.xml` has series, number, volume,
      authors, genres and language.
- [ ] **4.4** Force a failure (download a chapter, then block the source or pull the network).
      The item shows as failed with a readable reason and **Retry** works once the network is back.
- [ ] **4.5** The chapter list's **Wanted** toggle and the series monitor mode stick after a reload.
- [ ] **4.6** Grab a release with each torrent client kind the release touches (qBittorrent,
      Transmission, Deluge) against a live instance: the row shows progress, the import runs on
      completion, and Settings > Download client > Test reports a bad password as a login failure.
      Recorded-handler tests cannot catch a wrong RPC field name.
- [ ] **4.7** Point Settings > Indexer at a live Jackett (`linuxserver/jackett`) when the release
      touches indexers: Test passes, the indexer checklist lists the configured trackers, a release
      search returns results with seeders and leechers that match Jackett's own UI, and a grab of
      a magnet-only result reaches the client. Then switch back to Prowlarr and check its indexer
      selection is still there.
- [ ] **4.8** Page conversion, when the release touches images or the converter: under
      **Settings → Library → Page conversion** pick WebP and download a chapter. The download
      completes without waiting on the encode, the card shows it under New downloads, and within a
      minute or so the CBZ has WebP pages for JPEG. PNG pages become lossless WebP only with **Keep PNG pages
      lossless** on, otherwise they follow the chosen stop. Open a chapter in the
      reader while it is still queued: it stays as downloaded until ten minutes after you stop
      reading. Repeat with AVIF. Run the library pass on a
      small series: it shows what it saved, pausing and resuming works, and the originals are in
      `.maki-trash/<series id>/conv-*`. The chapter still opens in the reader.

## 5. Reader [both]

Use a scratch series here: reaching a chapter's last page marks it read and adds stats and XP.

- [ ] **5.1** Open a downloaded chapter. Pages load, and paging with the keyboard, click zones and
      the page strip all work.
- [ ] **5.2** Switch paged, double-page, 1:1 and continuous scroll. Each renders correctly.
- [ ] **5.3** Leave mid-chapter and reopen: it resumes on the right page.
- [ ] **5.4** With **Auto-advance to next chapter** off, finish the chapter. The end screen offers the next
      chapter, and the chapter now shows as read on the series page and in **Continue reading** on
      Home. (With auto-next on, the reader goes straight into the next chapter instead, which is expected,
      unless a chapter in between isn't downloaded.)
- [ ] **5.5** Incognito toggle: reading with it on writes no progress.
- [ ] **5.6** Phone width (375px): the reader and the series page are usable, nothing overflows
      sideways.
- [ ] **5.7** Enhance, when the release touches the reader or the enhance engine: in the settings
      popover set **Enhance** to Always with **Balanced**. Paged, double-page and continuous scroll
      each show sharper pages, including after a crop or a split. Switch to Light and Strong, then
      Off, and the plain pages return. With Auto in a small window nothing is enhanced, and
      maximised on a large monitor it is.
- [ ] **5.8** Hold-to-compare: holding **H** shows the original page and releasing it brings the
      enhanced one back. Holding the toolbar button does the same, and so does a touch hold.
- [ ] **5.9** Save a chapter for offline with Enhance on, go offline and open it. Pages show,
      enhanced by the browser method, and a server method falls back to Balanced. Nothing errors.

## 6. Library, Home, Discover, Stats [both]

- [ ] **6.1** Library: grid and list view, a filter, a saved filter, bulk Wanted. Nothing errors.
- [ ] **6.2** Home: every rail loads or shows its empty state. Drag-reorder a rail, reload, the
      order stuck.
- [ ] **6.3** Discover: recommendations and Browse rails load once the catalogue has downloaded.
      Hide a recommendation from its menu and it disappears (this path uses `randomUUID`).
- [ ] **6.4** Stats: Overview, Library and Progress tabs render and reflect the reads from
      section 5.
- [ ] **6.5** Notifications inbox opens and entries can be marked read.

## 7. Settings and admin [both]

- [ ] **7.1** Every Settings tab opens without a console error. Change a setting, reload, it stuck.
- [ ] **7.2** Manage sources: disable a source and reorder two, reload, both stuck.
- [ ] **7.3** Notifications: add a webhook connection (any request bin) and **Test** delivers.
- [ ] **7.4** OPDS: enable it, **Copy** the feed URL, and fetch the URL with `curl`. The feed lists
      the library. The OPDS token is refused on `/api/v1`.
- [ ] **7.4a** Komga API: switch it on in the OPDS card and run
      `curl -H "X-API-Key: <token>" http://<host>/komga/api/v1/series`. It lists the library; without
      the header it answers 401. In Mihon, add the Komga extension with that address and key, read a
      chapter with the Komga tracker on, and the chapter shows as read in Maki.
- [ ] **7.5** Backup: create one and download it. The zip has `maki.db`, `config.json` and
      `manifest.json`, and no `dataprotection-keys`.
- [ ] **7.6** Health page: run a scan. It completes and lists the library files.
- [ ] **7.7** Switch the UI language, then theme and accent colour. Pages redraw with no raw message
      ids or English left in obvious places.
- [ ] **7.8** Suwayomi, when the release touches it: start `ghcr.io/suwayomi/suwayomi-server:stable`,
      add an extension store in its UI and install one English extension. Set its URL under
      **Settings → Integrations → Suwayomi**; **Test** reports the version and source count.
      **Manage sources** opens filtered to Suwayomi with that extension's source listed, switched
      off; turn it on and save. If the extension has an "all" source, it needs **Set up** (a chapter
      language) before its switch works. Add a series that source carries: it auto-matches there, a chapter downloads
      from it, and its search results show covers. Stop the container: the Health page shows
      Suwayomi failing on its next refresh while the series' other sources keep syncing. Start it,
      uninstall the extension: Health names the source as no longer installed.
- [ ] **7.9** PWA and offline, on the secure origin only (over the LAN IP the offline and push
      parts must be hidden, not broken). The app is installable, and the service worker is
      registered with the current precache after an upgrade. **Save for offline** on a chapter,
      then switch the browser to offline: the chapter opens and pages turn. Read a few pages
      offline, go back online, and the progress shows in Maki and on the right day in Stats.
      **[manual]** Install it on a phone, and turn on **Settings → Preferences → Push
      to this device**: the test push arrives.
- [ ] **7.10** KOReader sync, when the release touches kosync or OPDS: with a device or the
      KOReader emulator, point **Progress sync → Custom sync server** at
      `/api/v1/kosync`, register with the OPDS token as the username, push progress from a
      downloaded chapter and confirm it shows as read in Maki. Then move the position in Maki's
      reader and **Pull progress** returns it. A wrong token is refused.
- [ ] **7.11** Image formats, when the release touches NetVips or the image libraries: a chapter
      containing JPEG, PNG, WebP, AVIF and GIF pages opens in the reader and in the Health page
      preview, covers render for each, and none of them logs a loader error.
- [ ] **7.12** Server upscaling, when the release touches the upscaler, the image libraries or the
      Docker image: on a fresh container, start with an empty config folder and confirm the log is
      clean. Under **Settings → Library → Server upscaling** enable the tier and a model. It
      downloads and shows Ready. **Test speed** returns a time. Pick that model as the reader's
      Method on a scratch series: pages show Balanced, then swap to the server result. Lower the
      cache cap to 128 MB, page through several chapters, and `cache/upscale` stays under it.
      **Clear cache** empties it. Repeat the model load on both `amd64` and `arm64` images.

## 8. Upgrade from the previous release

Most self-hosters upgrade rather than install fresh, and migrations only run forward. The config
template is already an upgrade, but it holds no downloads or reading history, so this section
builds some on the old version first.

- [ ] **8.1** `new-instance.ps1 -Image ghcr.io/orbitmpgh/maki:latest` (the previous release). Add
      a series, download and read a chapter, import one fixture series.
- [ ] **8.2** `new-instance.ps1 -Reuse <that run folder>` starts the `rc` image on the same data.
      It boots, the log shows a pre-migration backup was taken if the release has migrations, and
      one exists in the run's `config/backups`.
- [ ] **8.3** You are still signed in. The series, its files, read progress and settings from 8.1
      are all intact.
- [ ] **8.4** Queue another download on the upgraded instance and read it: the same flow still
      works end to end.
- [ ] **8.5** If `EmbeddingModelProfile.Base` changed since the previous tag (its `Version`,
      `Dimensions` or `PrebuiltTag`), the prebuilt index for it is published **before** the release
      is tagged: `./distribution/publish-embeddings.ps1 -Cuda -Publish` uploads to the profile's
      `PrebuiltTag`. Without it every upgraded install skips its old-model vectors at load and has
      no semantic search or recommendations until an admin presses Build in settings, which is
      hours on a CPU. On the upgraded instance the log then shows the prebuilt index installing a
      few minutes after startup.
- [ ] **8.6** If a recommendation installer tag, format version, or whole-shelf ranking changed
      since the previous tag (for example Wave 2's `ease-table-v2-latest`, `page-share-feel-v2-latest`,
      and `page-share-v2-latest`, and Wave 3's `ranker-v1-latest`), publish the matching
      full-population artifacts **before** cutting the release tag (`reserveSpec=none`; the ranker's
      model is the one exception, see `docs/agent-notes/recommendations.md`). The four files belong
      together: the page-share tables are made from pages of one exact `ease-table.db`. Build them
      with the code that ships (`distribution/history/v25-factor-model.md`, "Publishing") and run
      the script from that same code, because an older packer leaves the factors out of the compact
      download. One run per file, in this order, each asking y/N before it uploads:
      1. `./distribution/publish-graph.ps1 -Graph ease -SkipExport -ArtifactsDir <folder> -Publish`.
         Without `-SkipExport` it fits a new table, which the page-share tables do not belong to.
         Before answering y, check that it printed `factors    : 40000 titles` and `momentum   : 0.1`.
      2. The same with `-Graph pagesharefeel`, then `-Graph pageshare`, then `-Graph ranker`
         (`-SkipExport` changes nothing for these three).

      The default `-Graph both` covers only the vote and co-read graphs. Upgraded installs then pull
      the matched files instead of running on stale local tables.

      Going back to v0.41.0 costs a new download of the reader table, which its job makes after the
      start. A `dev` build from before the factor model can go without the table until its next daily
      run or a restart.

## 9. Release-specific

- [ ] **9.1** For every `feat` and `fix` in `git log <previous tag>..dev`, do the thing it describes
      once in the browser on the insecure origin. This is where most regressions show up.
- [ ] **9.2** Anything new that copies to the clipboard, generates an id, or hashes in the browser
      gets tried on the insecure origin specifically.

## 10. Native builds

The `Native builds` workflow runs on the tag push, like the Docker one, and attaches its files to the
GitHub release once that exists (it waits up to 90 minutes for it). A release candidate gets the
same files, but installed copies never update to it: the tray only follows stable releases.

- [ ] **10.1** The workflow is green, and the release carries the Windows setup and portable zip,
      the Velopack feed (`releases.win.json`, `assets.win.json`, `RELEASES`, the `.nupkg` files)
      and both Linux tarballs.
- [ ] **10.2** **[manual]** On a Windows machine with the previous version installed, **Restart to
      update** appears within a few hours (or after restarting the tray) and installs this one.
      Settings > System > Updates shows the new version afterwards.
- [ ] **10.3** **[manual]** A fresh install from the setup exe opens the browser, starts with
      Windows, and only answers on localhost until network access is switched on.
- [ ] **10.4** **[manual]** The setup exe installs into a folder picked on its folder page (say
      `D:\Apps\Maki`), refuses a folder that already has other files in it, and the copy there
      updates and uninstalls like a default one. Uninstalling leaves `%LOCALAPPDATA%\Maki` alone.

## 11. Docs site

Do this before the release PR merges, and before `changes/` is emptied. The site deploys from `main`,
so what is on `dev` at the merge is what readers get.

- [ ] **11.1** For every entry in `changes/`, the docs in `site/src/content/docs/` describe the new
      behaviour. Also search the docs for statements the entry makes wrong (a setting that moved, "has
      no page in the interface", a default that changed). A patch release only needs the second half.
- [ ] **11.2** `reference/settings.md` has a row for every card in
      `frontend/src/pages/settings/registry.ts`, `reference/environment-variables.md` lists every
      `MAKI_` variable meant for users (its intro names the internal ones), and
      `guides/sources/built-in-sources.md` lists every source.
- [ ] **11.3** New or changed screens have a shot in `scripts/doc-shots/manifest.mjs`. In
      `scripts/doc-shots`, set `MAKI_VERSION=vX.Y.Z` to the new version (the default is the last tag on
      `main`), run `npm run shots` (about 20 minutes) and then `npm run publish`, with none failed. Look
      through `out/index.html` and the images git shows as changed.
- [ ] **11.4** `npm run build` in `site/` passes.
- [ ] **11.5** After the merge, the `Docs` workflow on `main` is green, and one page changed in this
      release shows the new text on <https://orbitmpgh.github.io/Maki/docs/>.

## Recording a run

Report each item as pass, fail or skipped. For a fail, give the steps, what happened, and the
console or log line. For a skip, say why. An agent should finish with a table of the failures and
skips only, not a full list of passes, and should not attempt fixes during the run.
