Maki is a self-hosted manga collection manager: add a series once and it keeps it complete. The interface is content-first and cinematic. By default the ground is a near-black tinted toward the accent, the ink is a cool off-white, and the accent is blush. The chrome stays quiet so the covers carry the colour.

Run `npm run ds:build` from `frontend/` to refresh the export in `design-system/out/project/`. The component cards are static examples. Storybook renders the running components and is the reference for interactions and states.

## Voice and copy

- Write plain, direct sentences, the way a developer explains something to a teammate. Say what happens: "Add series", "Refresh the catalogue", "Browse the catalogue", never "Submit" or "OK".
- Sentence case everywhere: buttons, titles, menu items. Labels and badges are sentence case too.
- Address the reader as "you" and the product as "Maki": "Maki finds its chapters and keeps it complete." No "we".
- State what is empty in the title. Add a line or action when it tells the user what would fill the space or how to proceed.
- Descriptions are optional across page headers, modals and empty states. Keep one short sentence when it gives a consequence, requirement, limit or explanation absent from the title.
- No em dashes. No emoji in UI copy. No filler words ("seamless", "robust", "leverage") and no "it's not just X, it's Y".
- Every string is translated (Maki ships in eleven languages). A status Maki has no word for is shown exactly as the server sent it rather than guessed at.

## Colour

**One accent, near-black ground.** `brand` is the only accent. It marks progress, selection, focus and the one primary action. Everything else is surfaces and neutral ink. Covers bring their own colour; the chrome stays out of their way.

**Appearance.** The app's picker makes two choices per user. A background: `Tinted black` (the default), `Night`, `Charcoal`, `Moss`, `Cover tint`, `OLED black`, `Light`, `Paper` or `Match system`. An accent: `Blush` (the default), `Indigo`, `Rose`, `Emerald`, `Amber`, `Vermilion`, `Teal` or `Plum`. Tinted black mixes every surface 4% from neutral black toward the active accent, so the ground belongs to whichever accent is on. Night is blue-black, Charcoal a neutral grey with warmer ink, Moss a faint green. Cover tint is Tinted black aimed at the cover on screen (the series page and Home's hero) instead of the accent, easing between covers; other pages fall back to the accent. OLED black is true black with depth drawn by lines instead of lift. Paper is the light theme on warm stock with a faint grain and a pressed edge instead of a cast shadow.

**Export presets.** Tinted black with Blush is the default. Each accent has a Tinted black preset, and each fixed background has a Blush preset. Cover tint shows its accent fallback. In the app, Home's hero and series pages supply the active cover colour. Match system uses Tinted black or Light based on the device.

**The layer ladder.** Build every screen from these, in order of height:
- `app-bg` is the page ground. Tinted black mixes the accent into the surface ramp, and Paper adds a faint grain. The app header and sign-in frame sit on the ground.
- `surface`: the default layer. Every Card, Paper and `Panel` sits here.
- `surface-2`: one step up. Tag chips, inputs at rest.
- `surface-raised`: overlays (modals, drawers, menus, popovers). Dark elevates by lightening (it aliases `surface-2`); light elevates by staying white and casting `shadow-raised`. Never assume one direction reads in both.
- `surface-sunken`: recessed wells. `app-bg` in dark, `#eceef6` in light.
- `surface-hover` for hover fills on rows and chips.

Borders are 1px `border`; hovered or emphasised edges take `border-strong`; row dividers inside tables use `hairline`.

**Ink.** Five steps, each 4.5:1 or better on `surface` in both schemes. `ink-hi` for titles, figures and the active item; `ink` for body copy; `ink-2` for secondary copy (chip labels, status words); `ink-3` for descriptions, labels and meta lines (Mantine's dimmed colour maps here); `ink-4` for timestamps and zero counts.

**Status.** Semantic hues live in tokens, never in Mantine's stock palette, so "Completed" is the same green on a cover, a badge and a table row and follows the light theme: `ok` (done, have it, good), `info` (happening now, still going), `warn` (waiting on you, or held up), `danger` (failed, broken, or removes something), `neutral` (nothing to report). The accent is never a status: it marks the user's own things and actions. Each has a `-soft` partner at 15% for a tinted fill behind it. Every status fill carries its own foreground, near-black in dark and white in Light: `ok-on`, `warn-on`, `info-on`, `danger-on` and `neutral-on`. Filled danger buttons are the exception: they sit on `danger-fill`, a deeper red, so their white labels hold 5.6:1. Status is always carried by a word or an icon as well as the hue.

**Kinds and scales.** A kind gets a hue it shares with nothing: `anime` (violet) for anime and watched chapters, `volume` (dusty mauve) for volume files. Content rating and release quality are rankings, not states, so they have their own steps and never borrow a status hue. Content rating rises from cool to hot: Safe `cr-safe` (teal), Suggestive `cr-suggestive`, Erotica `cr-erotica`, Pornographic `cr-explicit`. Quality is a medal scale: Official `q-official`, Scanlator `q-scanlator`, Aggregator `q-aggregator`, Unknown `neutral`, Volume `volume`. Each of these has `-on` and `-soft` partners like the status hues. A catalogue score is not a state either: it is drawn in `rating` gold at every value, with the number in `ink-hi`. Tag buckets are the one accepted exception and keep status hues: Core `danger`, Defining `anime`, Recurrent `ok`, Incidental `neutral`.

**Other palettes.** `rating` is the star colour. `tier-1` to `tier-6` (with `-soft` fills) colour the achievement ladder: bronze, silver, gold, platinum, diamond, then the accent at the top; locked badges keep their shape and drop the colour. `chart-1` to `chart-6` are the categorical set for charts only (`chart-1` is the accent); a chart uses a status hue only when the series shows that state. `mark-cream`, `mark-nori`, `mark-ink` and `mark-blush` belong to the brand mark only. The raw Mantine palettes (`indigo-0` to `indigo-9`, `rose-*`, `emerald-*`, `amber-*`, `dark-0` to `dark-9`) exist for Mantine `color` props that need a shade; reach for the semantic tokens first.

**Contrast rules.** Filled primary buttons and accent corner cues use `brand-on`. Mantine's primary contrast token `primary-on` colours the chapter chip on Home covers. Status fills pair with their matching foreground, such as `ok-on` on `ok`. The destructive button uses white on `danger-fill`. Brand text on surfaces uses `brand-fg`, and brand text on cover art uses `brand-fg-on-art`.

**Remaining gaps**, kept exact and flagged in each token's note: `tier-1`, `tier-5` and `tier-6` read between 3.7 and 4.4:1 on dark `surface`, and `rating` is 3.3:1 on white. Use them for icons and rims, not small text.

## Type

Two families. **Bricolage Grotesque** (`display`) is for names and figures: page, section and modal titles, every series title (hero, cover cards, rows) and the headline numbers. **Onest** (`sans`) sets everything that is read or operated, and carries Cyrillic, so the Russian locale sets in the same face. Bricolage has no Cyrillic or CJK, so those titles fall through to Onest by the stack. Antialiasing is on.

- Titles: `display` (series hero, Rewind, up to 4rem), `route` (up to 2.8rem), `page-title` (up to 2.75rem, every `PageHeader`), `feature` (up to 1.625rem), `section-title` (1.5rem, every `SectionHeader`). The series hero and the `PageHeader` title sit at 800 with -0.02em tracking, `section-title` at 700 with -0.02em, the rest at 700 with -0.025em. The brand wordmark in the navbar and on sign-in is its own class, not a tier.
- Headings: `h1` to `h4`, Mantine's Title scale (1.9rem 800, 1.5rem 800, 1.2rem 700, 1rem 700).
- Roles: pick the tier by what the text is, not how big you want it. `body` (0.9375rem, Mantine `sm`) is the default. `subhead` (1rem) and `section` (1.125rem) sit between body and the titles. `meta` (0.8125rem, Mantine `xs`) for labels, chips and status words, `micro` (0.8125rem, the same size as `meta`) is the floor for anything read (counts, table headers), `label` (0.8125rem) for sentence-case labels over figures, `badge` (0.78125rem) for badges only. `figure` (1.3125rem) for numbers.
- Figures (strips, stat tiles, the hero figures and the level) set in the display face through the `.figure` class: 700, -0.02em. Sizes stay per call site. Their labels are sentence case at `meta` size in `ink-3`.
- The same scale is exposed as CSS variables (`type-display` through `type-badge`); `display`, `route`, `page-title` and `feature` are fluid `clamp()` values, the rest fixed rem. If no tier fits, the scale gains a tier; call sites never get an off-scale size.
- Weights come from four steps: `fw-regular` 400 for text, `fw-semibold` 600 for names, labels and buttons, `fw-bold` 700 for titles and figures, and `fw-heavy` 800 for large titles in the display face only. A weight between two steps belongs on one of them.
- Fixed-width digits (the `.tnum` class) only where numbers stand under each other in a right-aligned column, or change while you look: progress, timers, selection counts. Sentences, badges, chips, dates and single figures use the normal digits.
- `mono` for naming-format tokens, paths and logs.

## Space and layout

- Spacing is Mantine's default scale: `spacing-xs` 10px, `spacing-sm` 12px, `spacing-md` 16px, `spacing-lg` 20px, `spacing-xl` 32px. Panels and modals pad at `spacing-lg`; operational pages at `spacing-md`; a `SectionHeader` sits `spacing-xl` below the previous section and `spacing-sm` above its content.
- `SectionHeader`: the count is plain text in `ink-4` (no pill), the rule is a flat 1px `border`, and the action is a `subtle` button in `ink-3` that can end in a chevron.
- Every row of figures is a `FigureStrip`: equal cells in one bordered strip, number over label, an optional delta chip beside the number and a hint line under the label. Library, Health, Activity, the import plan, Stats and Discover's Taste tab all use it; there are no separate stat tiles.
- `EmptyState` takes a `mood` for the inline form: the mascot at 56px beside the text (asleep for an empty queue or list, pleased when nothing is left to deal with, asking when it needs something from you). Page-level `art` states are unchanged.
- One rule for a section with nothing to list: `EmptyState compact` with a mood. When it stands in for a table or list that has no card of its own (Activity, Scrobble, Import, Health, Requests, Notifications), add `framed` so the dashed outline holds the table's place. Inside a card that stays (Stats panels, a settings section), leave the frame off; the card is the frame.
- `CoverCard` puts the publication status disc at the top right and the title, count and progress bar in the scrimmed footer. The Series cards preference picks a reading ring or places reading progress beside downloads in the bar.
- Discover and Library share the filter button and chip treatments. `CatalogueFilterBar` groups set filters at the front and folds extra unset filters into Add filter.
- Settings titles sit above the panel in the display face. One setting is one `SettingRow`: its name at the start, its control at the end, a hint below. A choice saves at once and says Saved, with Undo, beside its control; typed values wait for the card's Save, and the heading names what isn't saved. A row that opens a page or a window shows its value and an arrow; `SettingsRowsDrill` slides that page in inside the panel.
- Standard pages cap at `content-wide` (100rem), pages of settings at `content-narrow` (72rem), both centred; reading text at `content-prose` (42rem). Editorial sections breathe by `section-space`.
- Three page styles: standard, editorial (more air), operational (denser: tables at 40px rows, panels at `spacing-md`).
- The hero band (cover art bleeding behind the page title) is reserved for the series page, the Discover modal and Rewind. Panels over it are opaque `surface-2` with a `border` hairline, never glass. Never hang a panel or a band beside a `PageHeader`.

## Drill panels

Small settings panels that open in place share one grammar: the reader settings, the series page's "More actions" menu, the add card in the Discover modal and the Pause downloads panel (`DrillPanel` card).

- **The first page is a list of rows that show their current value**: the setting's icon in `brand`, its name, the value in `ink-3` and a chevron. A glance at the first page answers "what will happen" without opening anything.
- **A row opens a sub-page** that slides in from the right with a back header naming it; going back slides it out the other way and puts focus on the row that opened it. The panel's height eases to the new page.
- **A short choice is a segmented control with one line under it** saying what the current pick does. A longer list, or one whose options each need a sentence, is its own page of choices with a hint under each; picking one goes back.
- **What people check every time goes on the first page; what is usually left alone goes one level down** (the add card keeps Folder and Incognito up front and puts Monitor and the quality profile under Automation).
- **No dropdowns inside a panel.** A floating list over a raised panel blends into it; a page of choices does not. The primary action stays outside the sliding pages so it never moves.

## Shape, borders and depth

- Radii, smallest to largest: `radius-2xs` 2px (tiny marks), `radius-xs` 4px (small thumbnails, keys), `radius-sm`/`radius-control` 6px (badges, checkboxes), `radius-chip` and `radius-cover` 7px (tag chips and poster cards), `radius-thumb` 8px (row thumbnails), `radius-md`/`radius-surface` 9px (buttons, inputs, strips), `radius-hero` 12px (hero posters, hero panels, the brand-mark tile), `radius-lg`/`radius-overlay` 13px (panels and overlays), `radius-xl` 20px (large hero surfaces).
- Anything with round ends, whatever its height, takes `radius-pill`: progress bars and their fills, cover badges, seeds. Never set a radius of half the height by hand.
- No other radius. A value between two steps belongs on one of them.
- Panels carry a border and the 1px `shadow-card` in both schemes, and no accent edges. A panel that needs to report state does it with a `StatusDot` beside its title. No glows and no `backdrop-filter` anywhere: a selected or active thing takes a flat ring or fill, never a blurred halo, and anything floating over content is opaque.
- Shadows only where they read: `shadow-cover` and `shadow-cover-hover` on posters, `shadow-chip` under small floating chips, `shadow-stuck` under a sticky bar once content scrolls beneath it, `shadow-raised` for the light theme's floating layer (none in dark, where a shadow on near-black is invisible), `shadow-object` for borderless objects. Text and icons drawn on cover art use the `on-art-*` colours, never a raw white or black.
- Layers that need a stacking order use the `--z-*` steps (`z-sticky` 20, `z-nav-scrim` 99, `z-float` 100, `z-tip` 300). Small local values (1 to 5) inside a component are fine.
- Modals: centred, `radius-lg`, `spacing-lg` padding, a 60% scrim with no blur, a sectioned header over a hairline with only the body scrolling.

## Motion

{{MOTION}}
- Every animation is one of twelve movements, and the same event takes the same one on every screen. Shared as `mv-*` keyframes and classes in `theme.css`: **Fade** (content over its skeleton, old text or old picture), **Rise** (something new joins the page), **Open** (a surface floats over the page), **Step** (next or back inside one frame), and **Mark** (Pop for a small icon switched on, Tint for a row pointed out). Transitions: **Expand** (opens in place, `grid-template-rows`), **Fill** (an amount changes, never from zero on load), **Press** (scale 0.97). Measured in script: **Grow** (the small thing becomes the big one), **Glide** (one marker moves between targets), **Reflow** (a list changes order or members), **Follow** (a finger holds it).
- What comes in goes out the same way, one step shorter; a Rise leaves by fading alone. Old and new overlap, so no frame is empty. Only a first arrival is staggered: six items, 20ms apart.
- Content that replaces its skeleton goes through `ui/SkeletonSwap`: it fades in over the skeleton, and what is left of the height change glides.
- A list the user removes things from is wrapped in `ui/Reflow`: the item fades where it was, then its neighbours close the gap. Undo opens the gap again and points at what came back, a row with a soft fill, a card with a ring.
- Cover cards lift 4px on hover and the art scales to 1.05. A `StatusDot` pulses for work in flight.
- "Faster animations" (Settings > Appearance) sets `data-motion="fast"` on the root, which redefines every `--dur-*` at 0.55 of its length; script motion scales by the same factor.
- Under `prefers-reduced-motion` Rise, Open and Step keep their fade and lose their distance, a Tint stays for its time, and everything else that moves cuts.

## Focus and states

- Focus uses a 2px `focus-ring` outline at 2px offset. It follows `brand` on dark grounds and `brand-fg` on Light and Paper.
- Selection uses a flat `brand` border and ring on cards and series rows, or a 10% accent fill behind a table row.
- Nav active: a flat fill of brand at 13% with the icon in `brand-fg`. No bar at the edge, here or on any other chosen row.
- Active chip: `brand` border, brand at 35% fill, `ink-hi` text.
- Loading uses skeletons where the shape of the content is known. Figure strips keep the labels and blank the numbers. `DelayedLoader` waits before showing a spinner for a pending chunk or setting.
- Every list checks its query in one order (`ListState`): pending shows a skeleton, a failure shows a danger `Callout` with Retry, and the empty state shows only for a list that resolved with no rows.
- Text selection highlights in `brand-glow`.
- Dirty: a Settings section with unsaved edits shows Save and Discard beside an "Unsaved" marker in its heading row; both disappear once it matches what is saved.

## Settled patterns

- Label pills are a tint of their colour plus a 1px edge in the same colour.
- Colour carries state: in-flight progress is blue, accent is "you" (your selection, your place), done is green, waiting is amber, failed is red.
- Destructive icon buttons are subtle red at rest.
- Ops timestamps are relative ("3 min ago") with the absolute time on hover.
- One of each: one search box, one overflow button, one thumbnail, one callout, one note, one step strip. A new screen uses the shared component rather than a lookalike.

## Iconography

- Icons are **Phosphor** at the Regular weight, imported only from `frontend/src/lib/icons.tsx` (generated by `scripts/frontend/generate-icons.mjs` from `@phosphor-icons/core`; `*Filled` names use the Fill weight). Phosphor Regular is drawn on a 16px pixel grid, so **16px is the default** in buttons, menus, nav and table rows: it is the one size where its lines land on whole pixels. Avoid 14 and 15px, which render soft. 20 to 21px in headers and tiles; 11 to 13px inside badges, where the generator swaps in the Bold path automatically. There is no stroke setting.
- Icons inherit `currentColor`: an icon in a `SectionHeader` is `brand-fg`, in a badge white. The SVGs in the Icons group are the raw Phosphor files, filled with `currentColor`, so they show black where they are displayed as images.
- No sparkles. Recommendations and Discover use the compass, similarity the intersect, upgrades the circled up arrow.
- A status always pairs its colour with an icon or a word (the status helpers return both).
- No emoji in the interface.

## Logo

The mark is a maki roll with a face. It has a `mark-cream` body, `mark-nori` bands, `mark-ink` features and `mark-blush` cheeks. The sidebar puts the 32px mark in a 40px `brand-mark` tile with a tinted background and border, next to the “Maki” wordmark. “Manga manager” is the mark's accessible label. Its four expressions are awake, asleep, asking and pleased. The mark keeps its fixed colours in each theme.

## Export scope

Built from `OrbitMPGH/Maki` at {{REF}}. The export includes shared tokens, Latin font specimens and static component cards, with app icons and selected rules from `theme.css`. The app and Storybook cover full routes, runtime theme combinations, translated text and interactive states.
