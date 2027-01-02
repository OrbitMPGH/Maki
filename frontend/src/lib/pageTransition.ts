import { Component, createElement, useLayoutEffect } from 'react'
import { UNSAFE_createBrowserHistory, useLocation } from 'react-router-dom'
import type { HandedCover } from '../components/series/HeroPoster'
import { copyCover, farApart, placeOf, type CoverCopy, type CoverPlace } from './coverCopy'
import { holdTint, sampleShownCover, tintSettled } from './coverTint'
import { DUR, EASE_CSS, EASE_MOVE_CSS, MOVE, PAGE, pacedMs } from './motion'
import { motionEnabled, prefersReducedMotion, syncMotionPace } from './motionPrefs'
import { reapplyPendingScroll } from './navHistory'
import { pageScrollTop } from './pageScroll'
import { noteRoute } from './shownProgress'
import { webkit } from './webkit'

/**
 * Cross-fades between pages with the View Transitions API.
 *
 * BrowserRouter has no hook for this (React Router only offers `viewTransition` on the data
 * routers), so the app runs on its own history object and delays each route change until the
 * browser has captured the old page. The router's listener then runs inside the transition's
 * update callback, which waits for React to commit the new route before the new page is captured.
 * The scroll reset in ScrollMemory happens inside that window too, so the old page fades out where
 * the reader left it rather than jumping to the top first.
 *
 * Opening a series from a cover flies a copy of that cover into the series page's poster, and going
 * back flies the poster into the same cover if it is on screen. A flight goes without a view transition,
 * in every browser: one freezes the screen until the new page has rendered, and the copy has to move
 * from the press on (see "The cover flight" below). The pairing is found in the DOM (the clicked
 * link's image, the visible link to that series) rather than wired into each card. A cover that is not
 * a link to its series takes `data-series-cover={id}` to join in.
 *
 * Only a change of path animates. Filters, tabs and modals ride on search and state, and those
 * stay instant. Both the fade and the flying cover can be switched off per device under Settings >
 * Appearance (lib/motionPrefs.ts).
 */

export const appHistory = UNSAFE_createBrowserHistory({ v5Compat: true })

// A lazy route can hold the commit back while its chunk loads. Past this the transition gives up
// waiting and the new page arrives whenever it is ready.
const COMMIT_TIMEOUT_MS = 120

const disabled = () => !motionEnabled('pageTransitions') || prefersReducedMotion()

// The reader pages between chapters with its own motion, and a fade on top of it reads as lag.
const isReader = (path: string) => path.startsWith('/read/')

// Discover's tabs live under separate paths, so switching between them keeps the shared header and
// tab bar still while only the tab body fades.
const isDiscover = (path: string) => path === '/discover' || path.startsWith('/discover/')

const seriesId = (path: string) => /^\/series\/(\d+)\/?$/.exec(path)?.[1] ?? null

let shownPath = appHistory.location.pathname
let shownKey = appHistory.location.key
/** The entry React last drew. A change taken back before it was drawn never commits again. */
let committedKey = shownKey
/** Called with the key of the entry React just drew, or without one to let go of an older change. */
let settle: ((key?: string) => void) | null = null
let navToken = 0
let activeTransition: ViewTransition | null = null

let lastClick: { target: WeakRef<Element>; at: number } | null = null
document.addEventListener(
  'click',
  (e) => {
    lastClick = e.target instanceof Element ? { target: new WeakRef(e.target), at: performance.now() } : null
  },
  true,
)

interface CoverSnapshot {
  /** The cover it was taken of. */
  el: HTMLElement
  at: CoverPlace
  src: string | null
  title: string
}

let rememberedCover: { id: string; snapshot: CoverSnapshot; at: number; timer: number } | null = null

let nameOf: (id: number) => string | undefined = () => undefined
/** Where a series' title is known before its page is there (main.tsx). */
export function nameSeriesWith(lookUp: (id: number) => string | undefined) {
  nameOf = lookUp
}

/** What the card around `cover` calls the series, for one that no list in memory holds. */
function titleNear(id: string, cover: HTMLElement): string {
  for (let el: HTMLElement | null = cover, level = 0; el && level < 7; el = el.parentElement, level++) {
    const link = [...el.querySelectorAll<HTMLElement>(`a[href^="/series/${id}"]`)].find(
      (a) => seriesId(linkPath(a)) === id && !a.querySelector('img') && a.textContent?.trim(),
    )
    const title = (el.querySelector('.cover-title, .series-title, .series-hero-title') ?? link)?.textContent?.trim()
    if (title) return title
  }
  return ''
}

function snapshotCover(id: string, el: HTMLElement): CoverSnapshot | null {
  const at = placeOf(el)
  if (at.width <= 0 || at.height <= 0) return null
  const img = el instanceof HTMLImageElement ? el : el.querySelector('img')
  return { el, at, src: img?.currentSrc || img?.src || null, title: nameOf(Number(id)) ?? titleNear(id, el) }
}

/**
 * Records the cover element the next navigation to `/series/{id}` should fly from. Used by
 * controls in a portal (card menus) or overlays that close on click (`DiscoverDetailModal`), where
 * the click target is outside the card or the cover unmounts before the route updates.
 */
export function rememberCoverFlight(id: number | string, el: HTMLElement | null) {
  if (!el) return
  const snapshot = snapshotCover(String(id), coverIn(el) ?? el)
  if (!snapshot) return
  if (rememberedCover) window.clearTimeout(rememberedCover.timer)
  const entry = {
    id: String(id),
    snapshot,
    at: performance.now(),
    timer: window.setTimeout(() => {
      if (rememberedCover === entry) rememberedCover = null
    }, 1000),
  }
  rememberedCover = entry
}

/** Whether a cover was just remembered, so a window that closes leaves it to the page change. */
export const coverFlightDue = () => rememberedCover !== null && performance.now() - rememberedCover.at < 1000

/**
 * Finds the visible cover for `id` nearest `anchor` (walking up the card wrapper) and remembers it
 * for the next navigation to `/series/{id}`. Keeps portalled card menus anchored to their own card
 * instead of falling back to the first matching cover in the document.
 */
export function rememberCoverNear(id: number | string, anchor: Element | null) {
  if (!anchor) return
  const key = String(id)
  for (let el: Element | null = anchor; el; el = el.parentElement) {
    const cover = visibleCover(coversFor(key, el))
    if (cover) {
      rememberCoverFlight(key, cover)
      return
    }
  }
}

function consumeRememberedCover(id: string): CoverSnapshot | null {
  const entry = rememberedCover
  rememberedCover = null
  if (entry) window.clearTimeout(entry.timer)
  if (!entry || entry.id !== id || performance.now() - entry.at > 1000) return null
  const { el } = entry.snapshot
  return el.isConnected && onScreen(el) ? (snapshotCover(id, el) ?? entry.snapshot) : entry.snapshot
}

export function onScreen(el: Element): boolean {
  const r = el.getBoundingClientRect()
  return r.width > 0 && r.bottom > 0 && r.top < window.innerHeight && r.right > 0 && r.left < window.innerWidth
}

/**
 * The box a cover inside `link` occupies: the nearest clipping ancestor with rounded corners, which
 * is the card's visible shape rather than its image, whose hover zoom overflows it.
 */
export function coverIn(link: HTMLElement): HTMLElement | null {
  const img = link instanceof HTMLImageElement ? link : link.querySelector('img')
  if (!img) return null
  let fallback: HTMLElement | null = null
  for (let el: HTMLElement | null = img.parentElement; el && link.contains(el); el = el.parentElement) {
    const style = getComputedStyle(el)
    if (style.overflow === 'visible') continue
    if (parseFloat(style.borderTopLeftRadius) > 0) return el
    fallback ??= el
  }
  return fallback ?? img
}

const linkPath = (el: Element) => (el instanceof HTMLAnchorElement ? new URL(el.href).pathname : '')

/**
 * Links to the series page (search and hash aside), plus covers marked `data-series-cover` for the
 * places whose cover is not one: a thumbnail beside a title link, a cover that opens the reader.
 */
function coversFor(id: string, within: ParentNode): HTMLElement[] {
  const els = within.querySelectorAll<HTMLElement>(`a[href^="/series/${id}"], [data-series-cover="${id}"]`)
  return [...els].filter((el) => (el.dataset.seriesCover === id || seriesId(linkPath(el)) === id) && !el.closest('[data-lingering]'))
}

function visibleCover(els: HTMLElement[]): HTMLElement | null {
  for (const el of els) {
    const cover = coverIn(el)
    if (cover && onScreen(cover)) return cover
  }
  return null
}

const linkedCover = (id: string) => visibleCover(coversFor(id, document))

// Every match, not the first: a kept Discover page (KeptPages) holds a hidden one ahead of the series page's.
function heroPoster(): HTMLImageElement | null {
  return (
    [...document.querySelectorAll<HTMLImageElement>('img.series-hero-poster')].find(
      (el) => onScreen(el) && !el.closest('[role="dialog"]'),
    ) ?? null
  )
}

/** What was pressed within the last second. */
export const pressedElement = () => {
  if (!lastClick) return null
  if (performance.now() - lastClick.at >= 1000) {
    lastClick = null
    return null
  }
  const el = lastClick.target.deref() ?? null
  if (!el || !el.isConnected) return null
  return el
}

/**
 * The cover to grow from when leaving for `/series/id`: the one just clicked, or the cover for that
 * series nearest the click, which covers a title link beside its thumbnail, an "Open series" button
 * or menu item, and rows that navigate from script.
 */
function clickedCover(id: string): HTMLElement | null {
  const pressed = pressedElement()
  if (!pressed) return null
  const link = pressed.closest('a[href]')
  if (link && seriesId(linkPath(link)) !== id) return null
  for (let el = pressed.parentElement; el; el = el.parentElement) {
    const cover = visibleCover(coversFor(id, el))
    if (cover) return cover
  }
  return null
}

// No animation frame runs while the update callback is pending, so waits inside it use timers.
const tick = (ms = 0) => new Promise<void>((resolve) => setTimeout(resolve, ms))

let pageLoading: () => boolean = () => false
let subscribeLoading: ((onChange: () => void) => () => void) | null = null
/** Tells the transition when the new page is still waiting on its first data (main.tsx). */
export function holdCaptureWhile(
  loading: () => boolean,
  subscribe?: (onChange: () => void) => () => void,
) {
  pageLoading = loading
  subscribeLoading = subscribe ?? null
}

/**
 * Holds the capture until the new page's critical data is in, then lets React render it.
 * Event-driven when a query cache subscriber is registered so capture releases immediately when
 * data resolves instead of polling on 16 ms timer ticks.
 */
async function pageDataReady(deadline: number) {
  if (!pageLoading()) return
  const remaining = Math.max(0, deadline - performance.now())
  if (remaining === 0) return
  if (subscribeLoading) {
    await new Promise<void>((resolve) => {
      let done = false
      const finish = () => {
        if (done) return
        done = true
        window.clearTimeout(timer)
        unsub()
        resolve()
      }
      const unsub = subscribeLoading!(() => {
        if (!pageLoading()) finish()
      })
      const timer = window.setTimeout(finish, remaining)
      if (!pageLoading()) finish()
    })
  } else {
    while (pageLoading() && performance.now() < deadline) await tick(16)
  }
  await tick()
}

// Firefox draws the cross-fade on the main thread, where Chrome hands it to the compositor.
const fadeOnMainThread = typeof CSS !== 'undefined' && CSS.supports('-moz-appearance', 'none')

/**
 * The new page's first frame carries its mount work (rails measuring, observers reporting, images
 * starting), and in Firefox one long frame there could swallow the whole fade into a cut. The fade
 * waits on its first frame until frames come at speed again, or 200ms at most, then plays.
 */
function holdFadeUntilCalm(then: () => void) {
  const fades = (typeof document.getAnimations === 'function' ? document.getAnimations() : []).filter((a) =>
    (a.effect as KeyframeEffect | null)?.pseudoElement?.startsWith('::view-transition'),
  )
  for (const a of fades) a.pause()
  const deadline = performance.now() + 200
  // Two quick frames in a row: the first two after the capture always arrive back to back.
  let last = 0
  let quick = 0
  const step = (now: number) => {
    quick = last && now - last < 25 ? quick + 1 : 0
    if (quick >= 2 || performance.now() > deadline) {
      for (const a of fades) a.play()
      then()
      return
    }
    last = now
    requestAnimationFrame(step)
  }
  requestAnimationFrame(step)
}

/**
 * Rails and list rows skip layout while off screen (`content-visibility: auto`) and stand in at a
 * guessed height until the browser first decides whether they are on screen. It decides at the next
 * rendering, which a transition holds back until the new page is captured, so everything measured
 * meanwhile (the restored scroll offset, where the cover lands) and the capture itself used the
 * guesses, and Home then collapsed by the difference. A flight measures its landing just as early. The
 * attribute lays them out for real until a frame after the capture; after that each remembers its real
 * height when it is skipped again.
 */
let settling = 0
function settleLayout(): number {
  document.documentElement.dataset.pageSettling = ''
  return ++settling
}
/** Only the latest transition's release counts, so an earlier one can't pull it out from under it. */
function unsettleLayout(token: number) {
  if (token === settling) delete document.documentElement.dataset.pageSettling
}

/** The new page drifts up into place while it fades in (from `start`), alongside the view transition's cross-fade. */
function rise(fade: boolean, drift = true, start = 0) {
  const main = document.getElementById('main')
  if (!main) return
  const from: Keyframe[] = []
  const to: Keyframe = {}
  if (drift) {
    from.push({ transform: `translateY(${MOVE.rise}px)`, offset: 0, easing: EASE_CSS })
    to.transform = 'none'
  }
  if (fade) {
    from.push({ opacity: start, offset: 0, easing: EASE_MOVE_CSS })
    to.opacity = 1
  }
  for (const el of main.children) {
    if (!el.matches('.cover-ghost, [data-lingering]')) el.animate([...from, to], { duration: pacedMs(PAGE.rise) })
  }
}

/*
 * The cover flight.
 *
 * 1. The press: a copy of the cover takes off at once for where it will land, and the page under it
 *    fades. Where that is, is known from the last time: the poster's place in this layout, or the card
 *    this series was opened from.
 * 2. A frame later React gets the new address, so the movement is under way before it starts to render.
 *    In Safari a series page waits a few frames more, or the old page is cut off half faded.
 * 3. The new page is drawn (a series page as its skeleton, with the picture and title handed to it):
 *    the copy bends to the real place if that is another. The old page stands under it and fades out,
 *    so there is no dark moment in between; in Safari it is gone by now.
 * 4. The copy lands and scrolls along with the page, the cover under it shows, and the copy fades off it.
 */

interface Flight {
  id: string
  src: string
  copy: CoverCopy
  /** The page it took off from has been replaced, or is wanted back (`'restore'`). */
  left: (how?: Leaving) => void
  /** Shows everything it hid. The copy itself is the caller's. */
  end: () => void
  /** Runs with `end`. */
  shows: (() => void)[]
}
let air: Flight | null = null

let handed: { id: string; cover: HandedCover } | null = null
/** What the page before this one showed of the series, for its poster and title while it loads. */
export const handedCover = (id: string | undefined): HandedCover | null => (handed && handed.id === id ? handed.cover : null)

/** Whether a cover is on its way to the page of series `id`. */
export const coverInAir = (id: string | undefined) => air !== null && air.id === id

const POSTER_PLACE = 'maki-poster-place'
const MAX_PLACES = 6
/** Whatever moves the poster: the window, the sidebar, the reading direction, the text size. */
function layoutNow(): string {
  const root = document.documentElement
  const main = document.getElementById('main')
  const sidebar = main ? getComputedStyle(main).getPropertyValue('--app-shell-navbar-offset').trim() : ''
  return [window.innerWidth, sidebar, root.dir, getComputedStyle(root).fontSize].join('|')
}
function readPlaces(): [string, CoverPlace][] {
  try {
    return JSON.parse(localStorage.getItem(POSTER_PLACE) ?? '[]') as [string, CoverPlace][]
  } catch {
    return []
  }
}
/** The gutter the series page takes, wherever it is opened from. */
function seriesGutter(): number {
  const main = document.getElementById('main')
  if (!main) return 0
  const ruler = document.createElement('div')
  ruler.style.cssText = 'position: absolute; visibility: hidden; width: var(--column-gutter-start, 0px)'
  main.append(ruler)
  const { width } = ruler.getBoundingClientRect()
  ruler.remove()
  return width
}
/** Before the first series was opened in this layout: close enough to set off, and bent to the real place later. */
function likelyPlace(): CoverPlace {
  const sidebar = document.querySelector('.mantine-AppShell-navbar')?.getBoundingClientRect()
  const bar = document.querySelector('.mantine-AppShell-header')?.getBoundingClientRect()
  const taken = sidebar && sidebar.right > 0 && sidebar.left < window.innerWidth ? sidebar.width : 0
  const start = taken + Math.max(20, seriesGutter())
  const phone = window.innerWidth < 768
  const width = phone ? 104 : window.innerWidth <= 1100 ? 176 : 224
  return {
    left: document.documentElement.dir === 'rtl' ? window.innerWidth - start - width : start,
    top: Math.max(0, bar?.bottom ?? 0) + (phone ? 70 : 66),
    width,
    height: width * 1.5,
    radius: 'var(--radius-hero)',
  }
}
const posterPlace = () => readPlaces().find(([layout]) => layout === layoutNow())?.[1] ?? likelyPlace()
function keepPosterPlace(place: CoverPlace) {
  const layout = layoutNow()
  const known = readPlaces()
  const same = known.find(([key]) => key === layout)
  if (same && !farApart(same[1], place)) return
  try {
    localStorage.setItem(
      POSTER_PLACE,
      JSON.stringify([[layout, place], ...known.filter(([key]) => key !== layout)].slice(0, MAX_PLACES)),
    )
  } catch { /* storage unavailable; the likely place has to do */ }
}

/** The cards series were opened from, for the way back to that history entry. */
const openedFrom = new Map<string, { key: string; layout: string; at: CoverPlace }>()

const opacityOf = (el: Element) => Number(getComputedStyle(el).opacity)

/** What becomes of the page a cover took off from: nothing more, shown again, or replaced by the new one. */
type Leaving = 'drop' | 'restore' | 'replaced'

/** The gutters come from <main>, which takes on the new page's. */
const GUTTERS = ['--page-gutter-start', '--page-gutter-end', '--column-gutter-start', '--column-gutter-end']
// Showing a page as heavy as the Library a second time holds Safari up, so there the pages follow each other.
const crossFades = !webkit
/** How far the old page dims at the press; the rest goes while the new page fades in over it. */
const DIMMED = 0.6

/** Takes away the old page that still stands under the new one. */
let dropLingering = () => {}
/** Shows that page again where it stands, for a Back to it that still has to be drawn. */
let bringBack: (() => void) | null = null
/** How far it had come when it was let go of, for the same page to go on from. */
let broughtTo = 0

/**
 * Stands the page that was just replaced under the new one, where it was in the window, and fades it out.
 * A kept page is only hidden (KeptPages) and shows in place; one React let go of comes back in a box of its own.
 */
function linger(parts: { el: HTMLElement; box: DOMRect; gutters: string[]; opacity: number }[], done: () => void) {
  const undo: (() => void)[] = []
  const stands: HTMLElement[] = []
  let back = false
  let fade: Animation | null = null
  for (const { el, box, gutters, opacity } of parts) {
    // Taken back before the new page was drawn, so it still is the page.
    if (el.isConnected && el.getClientRects().length > 0) continue
    const style = el.getAttribute('style')
    let holder: HTMLElement | null = null
    if (!el.isConnected) {
      holder = document.createElement('div')
      // The series band is laid out by this class of <main>'s.
      holder.className = 'app-main-hero'
      holder.append(el)
    }
    const stand = holder ?? el
    stand.dataset.lingering = ''
    stand.inert = true
    const show = () => stand.style.removeProperty('display')
    show()
    // React hides a kept page again when it renders it once more in the background.
    const hidden = new MutationObserver(show)
    if (!holder) hidden.observe(el, { attributeFilter: ['style'] })
    Object.assign(stand.style, {
      position: 'fixed',
      zIndex: '-1',
      left: `${box.left}px`,
      top: `${box.top}px`,
      width: `${box.width}px`,
      margin: '0',
      padding: holder ? '0' : stand.style.padding,
    })
    if (holder) el.style.margin = '0'
    GUTTERS.forEach((name, i) => stand.style.setProperty(name, gutters[i]))
    if (holder) document.body.append(holder)
    fade = stand.animate({ opacity: [opacity, 0] }, { duration: pacedMs(PAGE.rise), easing: EASE_MOVE_CSS, fill: 'forwards' })
    stands.push(stand)
    undo.push(() => {
      hidden.disconnect()
      for (const run of stand.getAnimations()) run.cancel()
      if (holder) return holder.remove()
      // As React left it: hidden.
      if (style === null) el.removeAttribute('style')
      else el.setAttribute('style', style)
      el.inert = false
      delete el.dataset.lingering
    })
  }
  const drop = () => {
    if (dropLingering === drop) {
      dropLingering = () => {}
      bringBack = null
    }
    broughtTo = back ? opacityOf(stands[0]) : 0
    for (const step of undo.splice(0)) step()
    done()
  }
  if (!fade) return drop()
  dropLingering = drop
  bringBack = () => {
    back = true
    for (const el of stands) {
      el.animate({ opacity: [opacityOf(el), 1] }, { duration: pacedMs(DUR.fast), easing: EASE_MOVE_CSS, fill: 'forwards' })
    }
  }
  fade.finished.then(() => back || drop(), () => {})
}

function fadePage(opening: boolean, gone: () => void): (how: Leaving) => void {
  // Dimmed all the way when the page it goes back to shows under it already.
  const to = crossFades && !bringBack ? DIMMED : 0
  const seconds = crossFades || opening ? PAGE.leave : PAGE.rise
  const main = document.getElementById('main')
  const gutters = main ? GUTTERS.map((name) => getComputedStyle(main).getPropertyValue(name)) : []
  const timing = { easing: EASE_MOVE_CSS, fill: 'forwards' as const }
  const pressed = performance.now()
  const parts = [...(main?.children ?? [])]
    .filter((el): el is HTMLElement => el instanceof HTMLElement && !el.matches('.cover-ghost, [data-lingering]') && el.getClientRects().length > 0)
    .map((el) => {
      const from = opacityOf(el)
      const fade = el.animate({ opacity: [from, Math.min(from, to)] }, { ...timing, duration: pacedMs(seconds) })
      // Read off the animation, since an element that left the page has no computed style, and with its time
      // counted from the press: until the next frame script sees one that hasn't begun, while the screen shows it.
      const reached = () => {
        if (fade.playState === 'running') fade.currentTime = performance.now() - pressed
        return from + (Math.min(from, to) - from) * (fade.effect?.getComputedTiming().progress ?? 1)
      }
      return { el, box: el.getBoundingClientRect(), gutters, fade, reached }
    })
  return (how) => {
    const now = parts.map((part) => ({ ...part, opacity: part.reached() }))
    for (const { fade } of parts) fade.cancel()
    if (how === 'replaced' && crossFades) return linger(now, gone)
    if (how === 'restore') {
      for (const { el, opacity } of now) el.animate({ opacity: [opacity, 1] }, { ...timing, fill: 'none', duration: pacedMs(DUR.fast) })
    }
    gone()
  }
}

// Past this the copy gives up on a page that doesn't come, and the old one shows again.
const FLIGHT_PATIENCE_MS = 1500

function takeOff(id: string, src: string, at: CoverPlace, from: HTMLElement | null, expected: CoverPlace | null, opening: boolean): Flight {
  const copy = copyCover(src, at)
  const img = from instanceof HTMLImageElement ? from : from?.querySelector('img')
  if (img) img.dataset.coverLanding = ''
  if (expected) copy.flyTo(expected)
  sampleShownCover(img)
  const leavePage = fadePage(opening, () => {
    if (img) delete img.dataset.coverLanding
  })
  let away = false
  const flight: Flight = {
    id,
    src,
    copy,
    shows: [],
    left: (how = 'drop') => {
      if (away) return
      away = true
      window.clearTimeout(patience)
      leavePage(how)
    },
    end: () => {
      flight.left('restore')
      if (air === flight) air = null
      for (const show of flight.shows) show()
      flight.shows = []
    },
  }
  const patience = window.setTimeout(() => {
    flight.end()
    copy.fade()
  }, FLIGHT_PATIENCE_MS)
  air = flight
  return flight
}

const nextFrame = () => new Promise<void>((resolve) => {
  requestAnimationFrame(() => resolve())
  // A tab in the background has no frames.
  window.setTimeout(resolve, 100)
})

/**
 * Hides the cover the copy will land on. Its page may not have rendered yet, or render again on the
 * way, so covers are marked as they arrive. Marks rather than a `<style>`: adding one, and removing it,
 * restyled the whole page in Safari, 230 to 250 ms each time on a library of 550.
 * Returns its removal; it also lifts itself in case the flight never ends.
 */
function hideLanding(opening: string | null, leaving: string | null): () => void {
  const root = document.documentElement
  if (opening) {
    root.dataset.coverLanding = ''
    const show = () => {
      window.clearTimeout(timer)
      delete root.dataset.coverLanding
    }
    const timer = window.setTimeout(show, FLIGHT_PATIENCE_MS)
    return show
  }
  if (!leaving) return () => {}
  const hidden = new Set<HTMLImageElement>()
  const hide = () => {
    for (const el of coversFor(leaving, document)) {
      for (const img of el instanceof HTMLImageElement ? [el] : el.querySelectorAll('img')) {
        img.dataset.coverLanding = ''
        hidden.add(img)
      }
    }
  }
  hide()
  // Runs before the paint that would show what was just added.
  const observer = new MutationObserver(hide)
  observer.observe(document.body, { childList: true, subtree: true })
  const show = () => {
    window.clearTimeout(timer)
    observer.disconnect()
    for (const img of hidden) delete img.dataset.coverLanding
  }
  const timer = window.setTimeout(show, FLIGHT_PATIENCE_MS)
  return show
}

// How long the copy looks for its place on the new page. A list left scrolled needs a few frames to
// mount the row again; a card that a filter took away never comes.
const LANDING_MS = { opening: 1000, returning: 250 }
// Without a known card to go back to it stands still over the new page meanwhile, and most pages have
// none (Health, Settings), so it gets just the frames a list needs to mount its rows.
const UNKNOWN_LANDING_FRAMES = 2

/** The new page is drawn, but not painted yet. */
async function touchDown(
  flight: Flight,
  opening: string | null,
  leaving: string | null,
  expected: CoverPlace | null,
  arrival: { stayed: boolean; from: number },
) {
  const { copy } = flight
  flight.left(arrival.stayed ? 'restore' : 'replaced')
  flight.shows.push(hideLanding(opening, leaving))
  // Safari shows a page as heavy as the Library blank until it has painted it once, so there it just stands.
  if (!arrival.stayed && (opening || !webkit)) rise(true, false, arrival.from)
  const settled = settleLayout()
  const find = () => {
    if (opening) return heroPoster()
    reapplyPendingScroll()
    return linkedCover(leaving!)
  }
  const deadline = performance.now() + (opening ? LANDING_MS.opening : LANDING_MS.returning)
  let target = find()
  const homeless = !opening && !expected
  for (let frame = 0; !target && air === flight && performance.now() < deadline; frame++) {
    if (homeless && frame === UNKNOWN_LANDING_FRAMES) break
    await nextFrame()
    if (air === flight) target = find()
  }
  requestAnimationFrame(() => requestAnimationFrame(() => unsettleLayout(settled)))
  if (air !== flight) return
  if (target) {
    const place = placeOf(target)
    if (opening && pageScrollTop() === 0) keepPosterPlace(place)
    if (!expected || farApart(expected, place)) copy.flyTo(place)
    await copy.landed()
    if (air !== flight) return
    copy.anchor()
    // The page may have loaded, or its rows found their real height, since.
    target = target.isConnected ? target : find()
    if (target && onScreen(target) && farApart(copy.place(), placeOf(target))) {
      copy.flyTo(placeOf(target))
      await copy.landed()
    }
    const img = target instanceof HTMLImageElement ? target : target?.querySelector('img')
    await Promise.race([img?.decode().catch(() => {}), tick(300)])
    if (air !== flight) return
  }
  flight.end()
  if (homeless && !target) return copy.leave()
  // The card underneath carries its title and badges, which the copy doesn't; a short fade hands over.
  copy.fade()
}

/** Another press on the same series while its page is on the way: the address it left, for the page to go to. */
let onTheWay: ((update: Update) => void) | null = null
type Update = Parameters<Parameters<typeof appHistory.listen>[0]>[0]

const push = appHistory.push
// The link still stands on the page it leads away from, so to React Router the second press is a new
// place, and Back would have to be pressed twice.
appHistory.push = (to, state) => {
  const here = appHistory.location
  if (onTheWay && state == null && appHistory.createHref(to) === appHistory.createHref(here)) appHistory.replace(to, here.state)
  else push(to, state)
}

const listen = appHistory.listen
appHistory.listen = (listener) =>
  listen((update) => {
    const from = shownPath
    const to = update.location.pathname
    const fromKey = shownKey
    shownPath = to
    shownKey = update.location.key
    if (from === to && onTheWay) {
      onTheWay(update)
      return
    }
    const token = ++navToken
    onTheWay = null
    const flying = !disabled() && motionEnabled('coverMorph')
    const left = seriesId(from)
    // Back to the page that still stands under this one: it stays there until it is drawn again, or nothing would show.
    if (flying && left && update.action === 'POP' && openedFrom.get(left)?.key === update.location.key) bringBack?.()
    else dropLingering()
    broughtTo = 0
    noteRoute(from, to)
    // Another tab may have flipped "Faster animations" since; the fade's length in theme.css keys off it.
    syncMotionPace()
    const inside = from === to || (isReader(from) && isReader(to)) || (isDiscover(from) && isDiscover(to))
    const opening = inside ? null : seriesId(to)
    const leaving = inside || opening ? null : seriesId(from)
    const id = opening ?? leaving
    const before = air
    const again = before && before.id === id ? before : null
    const remembered = opening ? consumeRememberedCover(opening) : null
    if (!inside) rememberedCover = null
    const cover = again || !id || remembered ? null : opening ? clickedCover(opening) : heroPoster()
    const outgoing = remembered ?? (cover ? snapshotCover(id!, cover) : null)
    if (!inside && !(again && opening)) {
      handed = opening && outgoing ? { id: opening, cover: { src: outgoing.src, title: outgoing.title } } : null
    }
    const src = again?.src ?? outgoing?.src

    // A link to the chapters opens the page at its list, so there is no poster to land on.
    const pastPoster = opening !== null && new URLSearchParams(update.location.search).get('tab') === 'chapters'
    const flies = id !== null && src && !pastPoster && flying
    if (!flies) dropLingering()
    if (!flies && before) {
      before.end()
      before.copy.fade()
    }
    if (inside || disabled() || flies) {
      try {
        activeTransition?.skipTransition()
      } catch {
        // Already settled.
      }
      activeTransition = null
    }
    if (inside || disabled()) {
      listener(update)
      return
    }

    if (flies) {
      const main = document.getElementById('main')
      if (opening && outgoing) {
        if (main?.contains(outgoing.el)) openedFrom.set(opening, { key: fromKey, layout: layoutNow(), at: outgoing.at })
        else openedFrom.delete(opening)
      }
      const card = leaving ? openedFrom.get(leaving) : undefined
      const expected = opening
        ? posterPlace()
        : update.action === 'POP' && card?.key === update.location.key && card.layout === layoutNow()
          ? card.at
          : null
      // Turned back under way, the copy is used again and the page's own cover has to go all the same.
      const poster = again && leaving ? heroPoster() : null
      const flight = takeOff(id, src, again ? again.copy.place() : outgoing!.at, outgoing?.el ?? poster, expected, opening !== null)
      if (before) {
        before.left()
        before.end()
        if (again) before.copy.remove()
        else before.copy.fade()
        air = flight
      }
      let latest = update
      let sent = false
      let stayed = false
      onTheWay = (next) => {
        latest = next
        if (sent) listener(next)
      }
      settle = (key) => {
        if (key !== undefined && key !== latest.location.key) {
          // The page it leaves, drawn late: its cover is in the air already.
          const late = leaving && air === flight ? heroPoster() : null
          if (late) {
            late.dataset.coverLanding = ''
            flight.shows.push(() => delete late.dataset.coverLanding)
          }
          return
        }
        settle = null
        onTheWay = null
        const arrival = { stayed, from: broughtTo }
        // After the commit's own layout effects, which scroll the page to where it belongs.
        queueMicrotask(() => {
          if (token !== navToken) return
          if (air === flight) void touchDown(flight, opening, leaving, expected, arrival)
          else if (!stayed) rise(true, !arrival.from, arrival.from)
        })
      }
      const send = () => {
        if (sent || token !== navToken) return
        sent = true
        listener(latest)
        // Taken back before the page it left was drawn: that page still stands, and won't commit again.
        if (latest.location.key === committedKey) {
          stayed = true
          settle?.(committedKey)
        }
      }
      // The movement's first frame goes out before React takes the thread.
      requestAnimationFrame(() => tick(opening && !crossFades ? pacedMs(PAGE.leave) / 2 : 0).then(send))
      window.setTimeout(send, 100)
      return
    }

    if (!document.startViewTransition) {
      listener(update)
      return
    }

    let settled = 0
    // Set when the new page did not commit in time, so the transition plays on the old one.
    let late = false

    let releaseTint = () => {}
    const transition = document.startViewTransition(() => {
      // A newer navigation (including one that bypassed transitions) already committed; do not
      // replay this older route over it.
      if (token !== navToken) return
      releaseTint = holdTint()
      listener(update)
      settle?.()
      const deadline = performance.now() + COMMIT_TIMEOUT_MS
      const committed = new Promise<void>((resolve) => {
        const done = () => {
          window.clearTimeout(timer)
          if (settle === done) settle = null
          resolve()
        }
        // Out of patience: the transition plays with the old page standing, so the new one fades in
        // when it does commit rather than popping in.
        const timer = window.setTimeout(() => {
          late = true
          done()
          settle = () => {
            settle = null
            if (token === navToken) rise(true)
          }
        }, COMMIT_TIMEOUT_MS)
        settle = done
      })
      return committed.then(async () => {
        if (late || token !== navToken) return
        if (opening || leaving) settled = settleLayout()
        // Lets the commit's passive effects run first, ScrollMemory's restore among them, so the
        // new page is captured where it will sit.
        await tick()
        await pageDataReady(deadline)
        // The new cover's tint, so it can ease in with the cross-fade.
        await Promise.race([tintSettled(), tick(Math.max(0, deadline - performance.now()))])
      })
    })
    activeTransition = transition
    transition.ready.then(
      () => {
        if (token !== navToken) {
          releaseTint()
          return
        }
        // The drift starts with the cross-fade so the two land together. WebKit's view transitions show the
        // new page as a still, so there the drift came out as a jump.
        const go = () => {
          if (token !== navToken) return
          if (!webkit && !late) rise(false)
          releaseTint()
        }
        if (fadeOnMainThread) holdFadeUntilCalm(go)
        else go()
      },
      () => releaseTint(),
    )
    const finishTransition = () => {
      if (activeTransition === transition) activeTransition = null
      releaseTint()
      // A couple of frames past the capture, so every rail has been laid out once and remembers it.
      if (settled) requestAnimationFrame(() => requestAnimationFrame(() => unsettleLayout(settled)))
    }
    transition.finished.then(finishTransition, finishTransition)
  })

/** Lets go of the standing page right before the commit that shows it, or its place under the page would stick to it. */
class BeforeCommit extends Component<{ at: string }> {
  getSnapshotBeforeUpdate(before: { at: string }) {
    if (before.at !== this.props.at) dropLingering()
    return null
  }
  componentDidUpdate() {}
  render() {
    return null
  }
}

/** Rendered inside the router: tells a pending transition the new route has committed. */
export function PageTransitionCommit() {
  const { key } = useLocation()
  useLayoutEffect(() => {
    committedKey = key
    settle?.(key)
  }, [key])
  return createElement(BeforeCommit, { at: key })
}
