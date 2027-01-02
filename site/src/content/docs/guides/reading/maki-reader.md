---
title: Maki's reader and shortcuts
description: Reading modes, reading profiles and the keyboard shortcuts in Maki's built-in reader.
---

For what the reader can do overall, see the [reader feature overview](/Maki/features/reader/). For
notes on pages, see [Chapter notes](/Maki/guides/reading/chapter-notes/).

## Reader settings

![Reader quick settings panel with the Auto (Manga) profile chip and Incognito at the top, Single, Double and Continuous layouts, direction, page fit, brightness and four colour filters, and rows for Wide pages, Page look, Enhance, Chapters and While reading](../../../../assets/ui/reader/settings-panel.webp)

The gear in the bottom bar opens the quick settings panel. On a phone or in a narrow window it is
**View** in the bottom bar, a sheet that also holds zoom and full screen. At the top sit the reading profile in use
and **Incognito**. Under them are the settings you change while reading: the layout, direction, page
fit, a brightness slider and four colour filters (none, gray, sepia, invert), each shown on the page
you are on. The rows under them show their
current value and open a page of their own:

- **Wide pages**, in the single page layout only.
- **Page look**: the background (dark, OLED black, white, grey, or **Auto**, which takes the colour
  of the page's edge and eases between pages) and **Crop borders**.
- **Enhance**, see below. **Method** is a row that opens a list of the methods on this device and on
  the server, each with a line on what it does or why it cannot be picked yet.
- **Chapters**: showing the chapter name when a new chapter opens, going on to the next chapter,
  **Skip recaps**, **Hide credit pages** and scrolling webtoon chapters.
- **While reading**: tap zones, the page number, **Notes beside the page**, **Progress rail**,
  **Adaptive scrolling** (Continuous only) and **Keep the screen awake**.

Each page opens in place with a back row at the top. `Esc` on one of those pages goes back to the
first one, and `Esc` there closes the panel.

## Reading modes

The layout setting picks the mode:

- **Single page** (`1`)
- **Double page** (`2`), two pages side by side. If the pairs are off, **Shift page pairs by one** (`S`)
  moves them, and the reader remembers it for that chapter on the device.
- **Continuous** (`3`), one scrolling strip that suits webtoons

Other settings:

- **Direction**: right to left for manga or left to right (`D`).
- **Page fit**: **Fit height**, **Fit width**, **Fit screen** or **Original size (1:1)**.
- **Max page width** (Continuous with **Fit width** or **Fit screen**) limits how wide pages get, so a
  wide screen can read in a column.
- **Crop borders** (`C`, paged layouts only) trims plain white or black margins.
- **Wide pages** (single page layout only): shown whole, split into two pages, or rotated to fit.
- **Tap zones**: in the paged layouts, tap or click the screen to turn the page. There are four
  layouts: **Sides** (back on one side, forward on the other), **L-shape**, **Kindle** (most of the
  page goes forward) and **Edges** (both edges go forward, for one hand). The zone size can be
  changed and back and forward swapped, and while you adjust them the zones are drawn on the page.
  In Continuous, the zone size sets the height of the top and bottom bands, see below.

In the Single and Double layouts you can also:

- **Pinch to zoom** around the point between your fingers. Ctrl and the scroll wheel, or a trackpad
  pinch, zoom the same way. While zoomed, drag with a finger or the mouse to move around the page.
  Double-tap zooms in on the spot you tapped.
- **Swipe** sideways to turn the page, following the reading direction. The page moves with your
  finger, with the next one beside it, and goes back when you let go early. Dragging with the mouse
  does the same. Mostly vertical drags are ignored, and a zoomed page pans instead.
- **Turn pages with the scroll wheel.** A page taller than the screen scrolls first, then turns from
  the bottom, and scrolling up from the top goes back. A trackpad swipe turns one page at most.

The mouse cursor hides after a couple of seconds at rest over the page.

## Continuous mode

With auto-advance on, the next chapter follows below the last page. A line between the two names it
and says how many pages are below. The title, the page number, notes and bookmarks go with the page
in the middle of the screen, and a chapter counts as read once its last page has left the middle.
Scroll back up and you are in the chapter before again. The end screen comes instead when chapters in
between are missing.

With tap zones on, a tap on the bottom third of the screen moves the strip down most of a screen,
and a tap on the top third moves it back. A strip of what you just read stays at the top so you keep
your place. `Space` and `Page Down` do the same, and `Shift` + `Space` and `Page Up` go back.

**Adaptive scrolling**, under While reading and on by default, makes those screen turns try to keep
panels and their dialogue together instead of cutting through them. Turn it off for plain screen
turns. Upgrading to 0.40.0 turned it on once for everyone, including saved reading profiles and
series overrides.

The auto-scroll button in the toolbar (or `A`) scrolls the strip for you, at one of ten speeds (`[`
slower, `]` faster). It pauses while your finger is on the screen or the toolbar is up, picks up
again after you scroll by hand, and carries on into the next chapter when auto-advance is on.
While it scrolls, reading time keeps counting and the screen stays awake. The five idle minutes
after which Maki stops counting and lets the screen sleep start when it stops.

Pinch, a trackpad pinch, or Ctrl and the scroll wheel zoom the strip. A zoomed strip scrolls sideways
too, and the toolbar shows **Reset zoom** until you are back at normal size.

**Progress rail**, under While reading, shows the chapter's progress as a thin line down the right
edge. With the bars up you can drag it to move through the chapter. Reopening a chapter brings you
back to where you stopped inside a tall slice, not to the top of that slice, on any device.

Webtoon chapters that open by repeating the end of the previous chapter get a **Skip recap** button,
which jumps to where the new pages start. **Skip recaps** under Chapters does it on its own.

**Hide credit pages**, also under Chapters, leaves out scanlator credit, recruitment, donation and
notice pages at the start and end of a chapter, and a group's banner joined to the top of a webtoon
slice. Maki looks for pages that repeat at the same edge of nearby chapters and reads their text, so
copyright pages, "to be continued" cards, title pages and covers stay. Your files are never changed,
finishing the last page shown still counts the chapter as read, and the reader settings show how many
pages were left out with a button to show them again. An admin can have Maki find credit pages for
the whole library in the background under **Settings → Library → Credit pages**.

## End of a chapter

In Continuous the next chapter follows below, see above. Where it can't, because you are half way
through it or it opens in another layout, keep scrolling (or pull, on touch) to open it. The prompt
names the chapter and fills a ring as you pull. The page you were on stays until the next chapter can
show its own. With auto-advance off, the end screen shows instead:

- About how much reading time is left in the series at your pace. Hover the page counter while you
  read for the same figure plus the rest of the chapter.
- On the last chapter of a series you have finished, it says so and asks for your final rating, with
  a one-tap **Keep** if you gave it a score so far.
- When you are caught up, a rough span for the next chapter, such as "usually comes in 1 to 2
  weeks", with how sure the estimate is. Never a date.
- If the next chapter finishes downloading while the screen is open, **Read** appears. Queued
  chapters show their download progress.
- If the next chapter you have skips one, for example from 13 to 15 because 14 isn't downloaded, the
  screen says so before you go on. This also happens with auto-advance on, and with the next chapter
  button in the toolbar.

![End of chapter screen for the last chapter on disk of Frieren, showing the read progress, the time left in the series, a line about wanted chapters, and Back to series, Stay here and Add a note](../../../../assets/ui/reader/chapter-end.webp)

![End of chapter screen for Frieren Ch. 63 warning that chapter 64 isn't downloaded, so reading on skips it, with Read Ch. 65, Back to series and Stay here](../../../../assets/ui/reader/missing-chapter.webp)

## Chapter list

Press `L`, or the series name in the top bar, for the list of chapters. On a phone it is **Chapters**
in the bottom bar. It follows the sorting you picked on the series page and marks what you have read,
the page you are on, and what is on its way. Type a number or a title to find a chapter, and choose
one to go there. A chapter you don't have yet can be
downloaded from its row.

## Page bar

![Reader in right to left order, with the page bar's rightmost segment lit and a thumbnail shown above a hovered segment](../../../../assets/ui/reader/page-bar.webp)

The bar along the bottom has one segment per page. Segments up to the page on screen are lit.
Pages ahead that the server has already upscaled show in a lighter grey. Hover a segment to see its
thumbnail. Click or drag to jump; the page changes when you let go. In right to left reading, page 1
is the rightmost segment. Bookmarked pages are flagged on the bar. Press `T` to open the page
thumbnails strip.

## Enhance

![Enhance page of the reader settings panel with Enhance on Always, Method set to Real-ESRGAN, While the server works on Strong, Upscale progress on Line, a Whole chapter switch and Don't enhance set to Volume](../../../../assets/ui/reader/settings-enhance.webp)

Enhance sharpens soft pages. Its controls are on the **Enhance** page of the settings panel:
**Enhance** (Off, Auto or Always), then **Method** and **Don't enhance** once Enhance is on. **While
the server works**, **Upscale progress** and **Whole chapter** appear only with a server method. Hold `H`, or the compare button in the top bar, to see
the original page. See [Page enhance](/Maki/features/page-enhance/).

## Reading profiles

A reading profile is a saved set of these settings, managed under **Settings → Reading → Reader
profiles**. A profile can apply automatically to one or more series types. Types no profile covers
use **Default**, which you can edit too.

Maki picks the settings for a series in this order, and the first one that is set wins:

1. The override you saved for that series.
2. The profile you pinned to the series.
3. The profile for the series' type.
4. Your reader defaults.

The chip at the top of the reader's settings panel shows which one is in use. Click it to change
it: the list offers **Auto** (labelled with the profile it picked, or **my defaults**), each of your
profiles, and **Just this series**. The line under it says what your next change will touch: this
series only, the profile in use, or your reader defaults.

![Reading profile menu open from the chip in the reader settings panel, with Auto (Manga) selected above Comic, Manga, Webtoon and Just this series](../../../../assets/ui/reader/profile-menu.webp)

**Incognito**, next to the profile chip, stops recording the current session.

## Keyboard shortcuts

Press `?` in the reader for the list. Keys are ignored while focus is in a text field, and
combinations with Ctrl, Cmd or Alt are left to the browser.

The table below lists the default keys. To change them, use **Change keys** at the bottom of the
list, which opens **Settings → Reading → Keyboard shortcuts**.

![Keyboard shortcuts sheet in the reader, grouped into Turning pages, Auto-scroll, Layout and Everything else, with a Change keys link](../../../../assets/ui/reader/shortcuts.webp)

| Key | Action |
| --- | --- |
| `→` | Next page. Reversed when reading right to left. |
| `←` | Previous page. Reversed when reading right to left. |
| `Space` / `Page Down` | Down a tall page, then the next page. In Continuous, down a screen. |
| `Shift` + `Space` / `Page Up` | Up a tall page, then the previous page. In Continuous, up a screen. |
| `A` | Auto-scroll on or off, in Continuous |
| `[` / `]` | Auto-scroll slower / faster |
| `Home` / `End` | First page / last page |
| `1`, `2`, `3` | Single page, double page, continuous |
| `D` | Switch reading direction |
| `S` | Shift page pairs by one, in double page |
| `C` | Crop borders on or off |
| `E` | Enhance on Always, or back to what you had |
| `+` (or `=`) / `-` | Zoom in / zoom out |
| `0` | Reset zoom |
| `F` | Full screen |
| `L` | Chapter list |
| `T` | Page thumbnails |
| `B` | Bookmark this page |
| `,` or `<` / `.` or `>` | Previous / next bookmark |
| `H` (hold) | Show the original page while the key is held, if enhancement is on |
| `Esc` | Closes what is open first: full screen, a panel, the page strip, then the bars. After that, back to the page you opened the chapter from, such as Home or the Library, or the series page after a reload or a link. |
| `?` | Show or hide the shortcut list |

:::tip
A button that has keyboard focus takes `Space` for itself. Click the page or move focus back to the
reader before using `Space` to turn pages.
:::
