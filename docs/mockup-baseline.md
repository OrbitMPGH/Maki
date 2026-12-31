# How to mock up a Maki feature

How a mockup for Maki gets built so it looks like Maki and not like a generic dashboard. For any agent or person asked for a mockup.

A mockup fits when it is built from Maki's real tokens, class names, components and data, and when it respects the owner's earlier rulings. Most bad mockups skip one of those and fill the gap with a model's default taste (glass panels, gradients, glows, sparkles, stat tiles, a hero on every page, hand-typed hex colours).

## Minimum path

Read only this, section 4 and the surface's own code before you start. Everything else here is reference: look it up when you need it.

1. `node docs/mockup-kit/new-mockup.mjs <your folder>/mockup.html` from the repo root. It copies the starter, links it to the kit and makes the icons and real covers if they are missing.
2. Read section 4 (the owner's rulings).
3. Read the surface's page or component (`frontend/src/pages/...`, `frontend/src/components/...`) and its stylesheet in `frontend/src/styles/<area>.css`.
4. Build in `mockup.html` with the app's class names and `var(--token)` values. Markup for shared components: `design-system/components/<Name>/preview.html`.
5. `node docs/mockup-kit/render.mjs "<your folder>/mockup.html?shell=1" <your folder>/mockup.png`, then look at every part of the PNG.
6. `node docs/mockup-kit/check-mockup.mjs <your folder>/mockup.html`, then go through section 5.
7. To share it (artifact, `html_preview`, another folder): `node docs/mockup-kit/bundle.mjs <your folder>/mockup.html <your folder>/mockup.bundle.html`.

**Never read `frontend/src/theme.css` for values.** It is over 17k lines and about 120k tokens. Values come through `var()` and the token list below. Only `grep -n` it for the class names of the surface you are changing.

## 0. The mockup kit

`docs/mockup-kit/` gives a static HTML page the app's real look without running the app.

| File | What it does |
|---|---|
| `new-mockup.mjs <out.html>` | Copies `starter.html` to `<out.html>`, rewrites its `data-kit` links relative to it, and runs the two `make-*` scripts when their output is missing. `--force` overwrites. |
| `starter.html` | A page with a `PageHeader`, `FigureStrip`, `SectionHeader`, real cover cards, `Panel`s and badges in the app's markup. |
| `maki-mockup.css` | The app's fonts, `design-system/preview.css` and `theme.css`, plus the variables Mantine sets at runtime. |
| `make-icons.mjs` | Writes `icons.js` from `frontend/src/lib/icons.tsx`: `<svg data-icon="IconPlus" data-size="16">` fills with the app's icon. |
| `make-covers.mjs [n]` | Copies about 30 covers (rated Safe) from `.simulated/MediaCover/` into `covers/` and writes `covers.js` and `covers/series.json` from `.simulated/maki.db`, opened read-only. The first four entries are the longest titles in the library. |
| `shell.js` | `?shell=1` wraps the page in the app sidebar (`NavLinks`, the brand row, search, the account footer). `?nav=discover` picks the active item. |
| `render.mjs <in.html[?query]> <out.png> [width] [scale]` | Full-page PNG, 1600px wide by default. |
| `bundle.mjs <in.html[?query]> <out.html>` | One self-contained file: the page after its scripts ran, the kit CSS inlined, Latin fonts and local images as `data:` URLs (about 1 MB). |
| `check-mockup.mjs <file...>` | Flags hex colours and token definitions in the mockup's own CSS, Google Fonts, a missing kit link, a direct `theme.css` link and a missing PNG. |

`icons.js`, `covers.js` and `covers/` are generated and git-ignored. Rendering and bundling need `npm ci` once in `scripts/readme-images/` (puppeteer-core); the fonts need `npm ci` in `frontend/`. `make-covers.mjs` needs `.simulated`, which only the main checkout has: in a worktree, run it from the main checkout or copy `.simulated` first.

**In the page:**
- **Theme:** `mockup.html?bg=paper&accent=indigo`. Backgrounds `tinted` (default), `night`, `charcoal`, `moss`, `oled`, `light`, `paper`; accents `blush` (default), `indigo`, `rose`, `emerald`, `amber`, `vermilion`, `teal`, `plum`. Query options combine: `?shell=1&bg=light`.
- **Covers:** `<div class="mk-grid-covers" data-covers="6" data-covers-from="4"></div>` fills with real cover cards (`data-covers-from="4"` skips the long titles). In script, `MAKI_SERIES` holds `id`, `title`, `status`, `year`, `type`, `chapters`, `onDisk`, `wanted`, `read`, `cover` and `coverSm`; `makiCover(s.cover)` gives the full-size image's URL and `makiCoverCard(s)` one card's markup.
- **Before and after:** `<div class="mk-compare"><figure><figcaption>Current</figcaption>...</figure><figure><figcaption>Proposal</figcaption>...</figure></div>`, and `.mk-changed` on each region of the proposal that differs.
- **Your own CSS** goes in the starter's `<style>` block, tokens only. **Your own script** is dropped by the bundle unless marked `data-keep`; mark it only if it is safe to run on the finished page, such as click handlers.

**Limits of the kit:**
- **Markup comes from React.** Components set some CSS variables inline (`FigureStrip` sets `--figures` to its cell count; covers set `--series-accent`). When copying markup, check the component's `.tsx` for `style=` props. For the exact markup of a whole page, open it in the running app and copy the element's outer HTML from devtools.
- **Mantine's own components** (Select, Menu, Tabs, Switch, Tooltip) are not in the kit. Use the `.mk-*` stand-ins (`.mk-button`, `.mk-badge`, `.mk-table`, `.mk-skeleton`, `.mk-segmented`, the modal shell in `design-system/preview.css`), or capture the real page.
- **Mantine palette shades** (`--teal-5`, `--dark-8`) exist only in the app. Use the semantic tokens.
- **Cover tint** needs the app's JavaScript to sample the cover, so `bg=cover` is not in the kit; mock it on Tinted black.

## Reference: where everything lives

| What | Where |
|---|---|
| Brand rules, in words | `design-system/README.md` (130 lines) |
| Token names and roles | the list below; `design-system/tokens.notes.json` (`usage`) for one token's job |
| Token values | through `var()` in the kit, never read out of `theme.css` |
| Mantine theme: palettes, font sizes, radii, shadows, headings | `frontend/src/theme.ts` (`themeBase`) |
| Static markup for each shared component | `design-system/components/<Name>/preview.html` and its `README.md` |
| Live components and their states | `frontend/src/components/ui/*.tsx` and `*.stories.tsx` |
| Page code and page CSS | `frontend/src/pages/`, `frontend/src/styles/<area>.css` |
| How a class is drawn today | `grep -n '\.<class>' frontend/src/theme.css`, then read a few lines around the hit |
| Icons | `frontend/src/lib/icons.tsx` (generated, names like `IconPlus`); check a name with `grep -n "export const IconX " frontend/src/lib/icons.tsx` |
| Brand mark and mascot expressions | `frontend/src/components/IconBrandMark.tsx` |
| Sidebar markup | `frontend/src/App.tsx` (`NavLinks`, `AppShell.Navbar`), `frontend/src/components/layout/SidebarFooter.tsx` |
| Real covers and series data | `docs/mockup-kit/covers/` and `covers/series.json`, made from `.simulated` |
| Earlier mockups and the owner's verdicts | `research/mockups/<date>-<topic>/` and `research/design-feedback/<date>-<topic>/` (git-ignored, main checkout only) |

**Fonts.** The kit loads them; nothing to set up.
- **Bricolage Grotesque** (`--font-display`, the trimmed files in `frontend/src/fonts/`): names and figures. Page, section and modal titles, every series title, headline numbers. Weight 700 at -0.025em, 800 (`--fw-heavy`) at -0.02em for the largest titles, -0.02em on section titles and figures.
- **Onest** (`--font-sans`, package `@fontsource-variable/onest`): everything read or operated. Body 0.9375rem at 400, labels and meta 0.8125rem, buttons 600.
- **Monospace** (`--font-mono`, the system's `ui-monospace`): paths, naming tokens, logs only.
- Fixed-width digits (`.tnum`) only in right-aligned columns and for numbers that change while you look. Headline numbers take `.figure`.
- No other faces, and no Google Fonts links.

**Tokens you will use most.** Names only; values differ per theme, so always read them through `var()`.
- Layers: `--app-bg`, `--surface`, `--surface-2`, `--surface-raised`, `--surface-sunken`, `--surface-hover`.
- Lines: `--border`, `--border-strong`, `--hairline`.
- Ink: `--ink-hi`, `--ink`, `--ink-2`, `--ink-3`, `--ink-4`.
- Accent: `--brand`, `--brand-hover`, `--brand-fg` (accent text on surfaces), `--brand-on` (text on an accent fill).
- Status: `--ok`, `--info`, `--warn`, `--danger`, `--neutral`, each with `-soft` (15% fill), `-on` (text on the fill) and `--danger-fill` for filled destructive buttons.
- Kinds and scales: `--anime`, `--volume`, `--rating`, `--cr-safe` to `--cr-explicit`, `--q-official` to `--q-aggregator`.
- Type sizes: `--type-display`, `--type-route`, `--type-page-title`, `--type-feature`, `--type-section-title`, `--type-section`, `--type-subhead`, `--type-body`, `--type-meta`, `--type-micro`, `--type-figure`. Weights `--fw-regular` to `--fw-heavy`.
- Radii: `--radius-control` (6), `--radius-chip`/`--radius-cover` (7), `--radius-thumb` (8), `--radius-surface` (9), `--radius-hero` (12), `--radius-overlay` (13), `--radius-pill`.
- Spacing (Mantine's scale, set by the kit): `--spacing-xs` 10, `-sm` 12, `-md` 16, `-lg` 20, `-xl` 32. Page widths `--content-wide` (100rem), `--content-narrow` (72rem, pages of settings), `--content-prose` (42rem).
- Shadows: `--shadow-card`, `--shadow-cover`, `--shadow-raised`, `--shadow-object`, `--shadow-stuck`.
- Motion: `--ease-move` (fades, and travel between two visible places), `--ease` (the distance of something that arrives, press feedback), `--dur-fast` to `--dur-slow`.

## 1. Where the baseline comes from (reference)

What each source answers, for when the minimum path is not enough.

1. **`design-system/README.md`: the rules.** Voice and copy, the one accent, the layer ladder, five ink steps, status hues and what each means, kinds and scales, type tiers, spacing, radii, shadows, motion, focus, drill panels, the "one of each" rule. Worth reading for a new page or a new component; a change inside one existing surface rarely needs it.
2. **`frontend/src/components/ui/`: the vocabulary.** `PageHeader`, `SectionHeader`, `Panel`, `FigureStrip`, `CoverCard`, `SeriesRow`, `TagChip`, `Callout`, `EmptyState`, `DrillPanel`, `OverflowButton`, `MonoValue`, `StatusDot`, `ConfirmDialog` and the rest. A new feature is almost always a new arrangement of these, not new parts. Each component's `design-system/components/<Name>/README.md` says when to use it.
3. **The page the feature lives on.** The new thing sits next to existing things, so it matches its neighbours: same section rhythm, same panel treatment, same density (standard, editorial or operational page).
4. **`docs/agent-notes/design-system.md` and the area note.** Grep for the component or idea: owner rulings with their reasons, and what was tried and rejected.
5. **The owner's rulings** (section 4). Claude sessions on this repo carry a memory of the owner's verdicts; GPT, Gemini and fresh agents don't, so section 4 is their copy.
6. **The running app on real data**, when the surface's current look matters more than a screenshot shows: the `.simulated` config (about 100 series), not `.devconfig` (four series hides density, rails and reason lines), captured at 1600px with headless puppeteer. The in-app browser pane caps at 800px.

## 2. How the thinking goes

These are the questions asked, in order, before any HTML is written.

**What job does the feature do, and for whom?** Maki has two halves. Home, Library, Discover, the series page and the reader are reader-first and cinematic: covers carry the colour and the chrome stays quiet. Settings, Health, Activity, Scrobble and Downloads are the self-hosting side: denser, tables at 40px rows, operational. A feature belongs to one half, and its look follows from that. Operational content on a reader page was rejected outright.

**Where does it sit, and what is already there?** Find the closest existing pattern on the same page or a sibling page and start from it. A new list of figures is a `FigureStrip`. A new small settings popover is a `DrillPanel`. A new section is a `SectionHeader` over content, `spacing-xl` below the previous section. A new destructive step is a `ConfirmDialog` with the house copy. If there is no close pattern, say so in the notes, because it is a real design decision the owner should see.

**What colour does each new thing get?** Walk the colour rules, never pick by eye:
- the accent (`brand`) means "you": your selection, your progress, your place, the one primary action;
- green done, blue happening now, amber waiting on you, red failed or removes, grey nothing to report;
- anime violet, volume mauve, rating gold, content-rating and quality scales each own their hue;
- every status also carries an icon or a word.
If the new thing fits none of these, raise it with the owner rather than borrowing a nearby hue.

**What weight and size does each piece of text get?** Pick the type tier by what the text is (`section-title`, `body`, `meta`, `micro`, `figure`), never by the size wanted. Names and figures in Bricolage Grotesque, everything read or operated in Onest. Fixed-width digits only in right-aligned columns and running counters.

**What does it look like in its other states?** Empty (`EmptyState` with a mood, framed if it replaces a table), pending (a skeleton in the content's shape), failed (danger `Callout` with Retry), full on real data, long titles, a phone width when the surface is used on phones (tables stack, segmented controls wrap).

**Does it hold in every ground?** Tinted black with Blush is the default, but the owner and users switch. At least check Light or Paper once: dark lifts by lightening, light lifts by staying white with `shadow-raised`, and a mockup that only works one way is wrong.

**Does it break a ruling?** Check section 4 last, before rendering.

## 3. How the mockup gets built

- **Use the real CSS.** Start from `new-mockup.mjs` and reuse the app's class names, so the mockup inherits the real tokens, fonts and component styles. No hex values, no token definitions of your own, no Google Fonts: copied values drift, the real stylesheet does not. `check-mockup.mjs` flags all three. The strongest mockups so far swapped content inside a captured real page rather than rebuilding the page around it.
- **Use real data.** The kit's covers and `MAKI_SERIES`: real titles of realistic length (including the long ones), real counts. Placeholder grey boxes and "Lorem ipsum" hide whether the design survives real covers and long titles.
- **Show the current look first**, then the proposal, at the same width and crop (`.mk-compare`), with `.mk-changed` on what differs. The owner should never hunt for the difference.
- **Frame full pages in the shell.** A Home, Discover or Stats redesign renders with `?shell=1` so it is judged inside the real sidebar.
- **Real copy, house voice.** Sentence case, plain verbs ("Add series", not "Submit"), no em dashes, no emoji, no filler, secondary text only when it adds a consequence or a limit.
- **Phosphor icons** through `data-icon` at 16px in controls and rows, 20px in headers. No sparkles; Discover is the compass.
- **Render and look at it.** Broken overflow, clipped text and wrong fonts are found in the PNG, not by reading the HTML.
- **Share the bundle, not the linked file.** The linked `mockup.html` only works inside the repo; `bundle.mjs` makes the copy for artifacts, `html_preview` and anything sent on.
- **Mockups stay in `research/`** (git-ignored), never in `frontend/`.

## 4. Settled rulings that mockups keep breaking

Each of these was shown to the owner and decided. Don't re-propose the rejected side. Synced with the owner's rulings on 2026-12-25; whoever records a new ruling appends it here as one line and updates this date. Lines marked (decided) are the owner's picks from the 2026-12-24 design pass that the app may not show yet: draw them in a mockup anyway, and drop the mark when they land.

**Frame and heroes**
- The hero band (cover art behind the title) is only for the series page, the Discover detail modal, sign-in and Rewind. Every other page is a plain `PageHeader` inside the page frame. No panel or band hung beside a `PageHeader` (Home's glance row beside the title on wide screens is the one exception).
- Never the cover twice in a hero, not cropped, smaller or mirrored. A low dose of cover colour in the ground is fine.
- No alt titles in heroes; the year goes in the type pill.
- The series page and the Discover modal are the model for the rest of the app: cover hero, big Bricolage title, poster, progress.
- Normal left sidebar or top bar. No vertical spine tabs, no vertical side text.
- Work pages (Activity, Health, Import, Notifications, Requests, Scrobble) and Stats are 100rem wide and centred. Settings and Page conversion are 72rem, centred: wider put a setting too far from its button. Home, Library, Discover and the creator page use the full window.
- Activity, Health's Overview and Scrobble have a side column that folds under the main one when narrow. Activity's history and Health's files open a details panel beside the list instead of a dialog, a sheet on a phone. Import and Requests have neither yet. The series page has no details panel.
- Large titles are narrower and tighter as they grow: Bricolage's size axis does it, so set a size and never a width.
- One slim bar, 48 px, stays at the top once a long page is scrolled. On a phone a page header is one row: title, icons, at most one filled button, the rest under "...".
- On a phone a bottom bar holds Home, Library, Discover, Search and Menu, with a strip for the last chapter above it in Library and Discover. The rest stands as tiles in the Menu sheet; there is no drawer. Dialogs and menus open as one kind of sheet with a grip, a title and 48 px rows or buttons.
- A notification about a series: cover, the series as the title, the news and the time under it, Read at the end.
- The bell holds only messages, one row each, and its number is the number of new rows. No Needs you block and no row of bare covers in it (2026-12-30).

**Surfaces and depth**
- No glass, no `backdrop-filter`, no glows, no radial wash behind a hero. Anything floating is opaque; selection is a flat ring or fill.
- Grouped content keeps its outline: figure strips, the Library index, Stats figures and the series synopsis stay bordered. Unboxing them was rejected twice ("printed on the background").
- Hero grounds stay at `app-bg`; lifting them washes the art out.
- A coloured panel edge means state only (warn, danger, attention), never decoration.
- No coloured left edge, rail or spine to show structure on rows. Separate groups with height, fill, gap and type size. The read-row accent stripe is the one kept use; unread notifications have none.
- Notices keep their coloured boxes. Only their stacking and order may change.

**Colour and life**
- Refine, don't strip. Removing colour, icons and section icons "lost a lot of life". The accent stays on section icons and should reach plenty of places, not only primary buttons.
- Figure deltas: up green, down red. Thumbs up and down keep green and red even at zero.
- A bar's colour says what it measures: read is the accent, on disk green, wanted a paler amber behind it, working blue, a share neutral, except in the accent under Your shelf and Biggest on disk. Its length is the number, never relative to the best row.
- Chapter tags: Next up pink, Recently added white, forecasts in Upcoming blue.
- Table pills stay pills; values-as-plain-text was reverted.

**Covers**
- Rounded corners, translucent rim, status disc at top right, title and progress on the cover over the "Mild" scrim. Don't move text under the cover or darken the scrim.
- Hover effects go on the card, never on the image (`filter` or `transform` on the image causes a compositor glitch).
- On cover cards the download bar stays the main mark and coloured, in the on-disk green. With Series cards set to show reading on the bar it is the accent, also when everything is read.

**Controls and settings**
- Settings panels that set a few options use the drill-panel grammar: rows showing their current value, sub-pages that slide in, segmented choices with one help line. No dropdowns inside a raised panel.
- A settings list that needs its own editor opens as a modal, not a new route under an unrelated section. Eight Settings tabs, no separate Quality tab.
- Catalogue filters stay inline and apply live; no side drawer.
- Library's Select and the dice stay visible, never folded into "...".
- Catalogue search is one full-width field with the Smart / Describe / Title selector set into its trailing end, the same place in every mode; Describe grows the field downward with Find series inside it (2026-12-21).
- One toolbar with fixed places (search, filters, then count, sort, view, "...") and one selection bar at the bottom. The toolbar stays while selecting, and the bar says how many picks a filter hides.
- One settings row for every control. Switches, short choices and order save at once with Saved and Undo beside them; text, numbers and passwords wait for Save in their own card, whose heading names them.
- Ctrl K is for getting around with the keyboard: pages first with nothing typed, and Enter on a series opens it. Read is there as the second button, never the one already chosen.
- "Show all" opens a full list, "Show more" unfolds text or adds rows in place, "View and add" opens the window of a series you don't have. Never "See all".
- The Home hero's bar shows only inside a chapter. The pill says "114 left" in every state, never "37 of 151 read".
- A message about missing content under content of the same kind (reviews) is a tinted `Callout`, never plain text: it read as part of the review above.
- Figures stay visual (strips, not folded text); the Library figure strip stays hidden on a phone.

**Behaviour that shows in a mockup**
- Rebuildable single items go with an Undo toast; the user's own writing asks to confirm; a delete names what can't be undone.
- A confirm with several consequences lists them as "goes", "stays" and "your choice", not as prose (decided).
- Problems that need the reader's action stand in one "Needs you" group on the work pages, the worst one also in the top bar. Nobody gets a row they can't act on (decided).
- Passing into another chapter has to be plain to see: in Continuous a break as wide as the screen with the chapter's name in large type.
- Lists: skeleton, then danger `Callout` with Retry on failure, then `EmptyState` only when the list is truly empty.

## 5. Before handing a mockup over

- `check-mockup.mjs` passes: kit linked, no hex values or token definitions of its own, no Google Fonts, a PNG beside it.
- Every element is an existing component or the notes say why a new one is needed.
- Colours traced to the rules in section 2; every status has an icon or word.
- Real covers and data from the kit; long titles tried.
- Empty, pending, failed and full states shown where the feature has them.
- Current look shown beside the proposal, changes marked.
- Desktop at 1600px (full pages with `?shell=1`); phone too if the surface is used on phones and layout changes, or say it wasn't mocked.
- Checked once on Light or Paper.
- Section 4 read through for anything the mockup breaks.
- The PNG was rendered and looked at, every section.
- A bundle made if the mockup will be published or previewed.
