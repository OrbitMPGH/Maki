import { useLayoutEffect } from 'react'
import { UNSAFE_createBrowserHistory, useLocation } from 'react-router-dom'
import { holdTint, tintSettled } from './coverTint'
import { DUR, EASE_CSS, EASE_MOVE_CSS, MOVE, PAGE, pacedMs } from './motion'
import { motionEnabled, prefersReducedMotion, syncMotionPace } from './motionPrefs'
import { reapplyPendingScroll } from './navHistory'
import { pageScroller } from './pageScroll'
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
 * Opening a series from a cover grows that cover into the series page's poster, and going back
 * shrinks the poster into the same cover if it is on screen. The pairing is found in the DOM (the
 * clicked link's image, the visible link to that series) rather than wired into each card, and the
 * flight is a copy of the cover laid out in the page itself (see flyCover). A cover that is not a
 * link to its series takes `data-series-cover={id}` to join in.
 *
 * Only a change of path animates. Filters, tabs and modals ride on search and state, and those
 * stay instant. Both the fade and the flying cover can be switched off per device under Settings >
 * Appearance (lib/motionPrefs.ts).
 */

export const appHistory = UNSAFE_createBrowserHistory({ v5Compat: true })

// A lazy route can hold the commit back while its chunk loads, and the series poster waits on its
// data. Past this the transition gives up waiting and the new page arrives whenever it is ready.
const COMMIT_TIMEOUT_MS = 120

const disabled = () => !motionEnabled('pageTransitions') || prefersReducedMotion()

// The reader pages between chapters with its own motion, and a fade on top of it reads as lag.
const isReader = (path: string) => path.startsWith('/read/')

// Discover's tabs live under separate paths, so switching between them keeps the shared header and
// tab bar still while only the tab body fades.
const isDiscover = (path: string) => path === '/discover' || path.startsWith('/discover/')

const seriesId = (path: string) => /^\/series\/(\d+)\/?$/.exec(path)?.[1] ?? null

let shownPath = appHistory.location.pathname
let settle: (() => void) | null = null
let navToken = 0
let activeTransition: ViewTransition | null = null

let lastClick: { target: Element; at: number } | null = null
document.addEventListener(
  'click',
  (e) => {
    lastClick = e.target instanceof Element ? { target: e.target, at: performance.now() } : null
  },
  true,
)

interface CoverSnapshot {
  rect: DOMRect
  src: string | null
  borderRadius: string
}

let rememberedCover: { id: string; el: HTMLElement; snapshot: CoverSnapshot; at: number } | null = null

function snapshotCover(cover: HTMLElement): CoverSnapshot | null {
  const rect = cover.getBoundingClientRect()
  if (rect.width <= 0 || rect.height <= 0) return null
  const img = cover instanceof HTMLImageElement ? cover : cover.querySelector('img')
  const src = img?.currentSrc || img?.src || null
  return { rect, src, borderRadius: getComputedStyle(cover).borderTopLeftRadius }
}

/**
 * Records the cover element the next navigation to `/series/{id}` should fly from. Used by
 * controls in a portal (card menus) or overlays that close on click (`DiscoverDetailModal`), where
 * the click target is outside the card or the cover unmounts before the route updates.
 */
export function rememberCoverFlight(id: number | string, el: HTMLElement | null) {
  if (!el) return
  const cover = coverIn(el) ?? el
  const snapshot = snapshotCover(cover)
  if (!snapshot) return
  rememberedCover = { id: String(id), el: cover, snapshot, at: performance.now() }
}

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
  if (!entry || entry.id !== id || performance.now() - entry.at > 1000) return null
  if (entry.el.isConnected && onScreen(entry.el)) {
    return snapshotCover(entry.el) ?? entry.snapshot
  }
  return entry.snapshot
}

function onScreen(el: Element): boolean {
  const r = el.getBoundingClientRect()
  return r.width > 0 && r.bottom > 0 && r.top < window.innerHeight && r.right > 0 && r.left < window.innerWidth
}

/**
 * The box a cover inside `link` occupies: the nearest clipping ancestor with rounded corners, which
 * is the card's visible shape rather than its image, whose hover zoom overflows it.
 */
function coverIn(link: HTMLElement): HTMLElement | null {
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
  return [...els].filter((el) => el.dataset.seriesCover === id || seriesId(linkPath(el)) === id)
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
  return [...document.querySelectorAll<HTMLImageElement>('img.series-hero-poster')].find(onScreen) ?? null
}

/**
 * The cover to grow from when leaving for `/series/id`: the one just clicked, or the cover for that
 * series nearest the click, which covers a title link beside its thumbnail, an "Open series" button
 * or menu item, and rows that navigate from script.
 */
function clickedCover(id: string): HTMLElement | null {
  if (!lastClick || performance.now() - lastClick.at > 1000) return null
  const link = lastClick.target.closest('a[href]')
  if (link && seriesId(linkPath(link)) !== id) return null
  for (let el = lastClick.target.parentElement; el; el = el.parentElement) {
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

// A poster or a flight's copy that is there but not decoded yet gets this much past the deadline.
const DECODE_GRACE_MS = 50

/**
 * Waits for the series poster to render and decode, so the cover lands on a real image. Looks once
 * even past the deadline: rendering the page can use it all up, and then the poster is just there.
 */
async function posterReady(deadline: number): Promise<HTMLImageElement | null> {
  for (;;) {
    const img = heroPoster()
    if (img) {
      await Promise.race([img.decode().catch(() => {}), tick(Math.max(DECODE_GRACE_MS, deadline - performance.now()))])
      return img.complete ? img : null
    }
    if (performance.now() >= deadline) return null
    await tick(16)
  }
}

/**
 * Rails and list rows skip layout while off screen (`content-visibility: auto`) and stand in at a
 * guessed height until the browser first decides whether they are on screen. It decides at the next
 * rendering, which a transition holds back until the new page is captured, so everything measured
 * meanwhile (the restored scroll offset, where the cover lands) and the capture itself used the
 * guesses, and Home then collapsed by the difference. The attribute lays them out for real until a
 * frame after the capture; after that each remembers its real height when it is skipped again.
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

/**
 * The new page drifts up into place while it fades in, alongside the view transition's cross-fade.
 * A flying cover measures where it lands at the start, so beside one the page only fades. The page's
 * children animate rather than <main>, since a flight's copy can sit in <main> (see flyCover).
 */
function rise(fade: boolean, drift = true) {
  const main = document.getElementById('main')
  if (!main) return
  const from: Keyframe[] = []
  const to: Keyframe = {}
  if (drift) {
    from.push({ transform: `translateY(${MOVE.rise}px)`, offset: 0, easing: EASE_CSS })
    to.transform = 'none'
  }
  if (fade) {
    from.push({ opacity: 0, offset: 0, easing: EASE_MOVE_CSS })
    to.opacity = 1
  }
  for (const el of main.children) {
    if (!el.classList.contains('cover-ghost')) el.animate([...from, to], { duration: pacedMs(PAGE.rise) })
  }
}

/**
 * The installed iOS app scrolls <main>, so a flight's copy sits in <main> and <main> has to be its
 * containing block. Held until the last copy is gone: dropped while a copy was still fading out, the
 * copy re-anchored outside the scroller and jumped by the scroll offset.
 */
let anchors = 0
let anchorSet = false
function anchorIn(scroller: HTMLElement): () => void {
  if (anchors++ === 0 && getComputedStyle(scroller).position === 'static') {
    scroller.style.position = 'relative'
    anchorSet = true
  }
  let released = false
  return () => {
    if (released) return
    released = true
    if (--anchors === 0 && anchorSet) {
      scroller.style.removeProperty('position')
      anchorSet = false
    }
  }
}

/**
 * Flies a copy of the cover from `from` (where it was on screen) into `target`, which stays hidden
 * until it lands.
 *
 * The copy lives in the page, not in the view transition's layer. That layer sits above everything
 * and is pinned to the viewport, so a flying snapshot covered the top bar and the sticky toolbars
 * and had to be chased from script as the page scrolled under it. Positioned in page coordinates at
 * z-index 1, the copy scrolls with the content for free, passes under the bars, and moves on a
 * transform alone, which the compositor keeps running while the new page is busy rendering.
 *
 * Built inside the update callback so the new page is captured with the copy at its start, and
 * started from the returned function once the transition is ready.
 */
function flyCover(
  from: DOMRect,
  target: HTMLElement,
): { decoded: Promise<unknown>; start: () => void; cancel: () => void } | null {
  const img = target instanceof HTMLImageElement ? target : target.querySelector('img')
  // A lazy card that has just remounted hasn't asked for its image yet, so currentSrc is still empty.
  const src = img?.currentSrc || img?.src
  if (!src) return null
  // The installed iOS app scrolls <main> rather than the window (lib/pageScroll.ts), so the copy has
  // to sit in <main> to move with it.
  const scroller = pageScroller()
  const host = scroller ?? document.body
  const unanchor = scroller ? anchorIn(scroller) : () => {}
  const origin = scroller
    ? (() => {
        const r = scroller.getBoundingClientRect()
        return { left: r.left - scroller.scrollLeft, top: r.top - scroller.scrollTop }
      })()
    : { left: -window.scrollX, top: -window.scrollY }

  const to = target.getBoundingClientRect()
  const ghost = document.createElement('img')
  ghost.className = 'cover-ghost'
  ghost.src = src
  ghost.alt = ''
  Object.assign(ghost.style, {
    left: `${to.left - origin.left}px`,
    top: `${to.top - origin.top}px`,
    width: `${to.width}px`,
    height: `${to.height}px`,
    borderRadius: getComputedStyle(target).borderTopLeftRadius,
  })
  const launch = `translate(${from.left - to.left}px, ${from.top - to.top}px) scale(${from.width / to.width}, ${from.height / to.height})`
  ghost.style.transform = launch
  host.append(ghost)
  target.style.visibility = 'hidden'

  let ended = false
  const end = () => {
    if (ended) return
    ended = true
    target.style.removeProperty('visibility')
    // The card underneath carries its title and badges, which the copy doesn't; a short fade hands over.
    const cleanup = () => {
      ghost.remove()
      unanchor()
    }
    ghost.animate([{ opacity: 1 }, { opacity: 0 }], { duration: pacedMs(DUR.base), easing: EASE_MOVE_CSS }).finished.then(cleanup, cleanup)
  }
  return {
    decoded: ghost.decode().catch(() => {}),
    start: () => {
      ghost.style.transform = 'none'
      ghost.animate([{ transform: launch }, { transform: 'none' }], { duration: pacedMs(PAGE.coverFlight), easing: EASE_MOVE_CSS }).finished.then(end, end)
    },
    cancel: () => {
      ghost.remove()
      ended = true
      target.style.removeProperty('visibility')
      unanchor()
    },
  }
}

/**
 * The page change without a view transition, once the new page has committed. No fade: a page held
 * back for its fade showed blank for as long as its first frame took, and a fade started at the
 * commit was over before anything was drawn. Until the commit the old page stays up, since React
 * renders the new one as a transition. The cover flies once the poster has rendered and decoded.
 * Also the path of a page that committed too late for its view transition.
 */
async function reveal(
  from: DOMRect | undefined,
  opening: string | null,
  leaving: string | null,
  release: ((fade: boolean) => void) | null,
  token: number,
) {
  const needsCoverLayout = Boolean(from && release)
  const settled = needsCoverLayout ? settleLayout() : 0
  // ScrollMemory's restore runs in the commit's passive effects, and the landing spot depends on it.
  await tick()
  if (from && release) {
    let incoming: HTMLElement | null = opening ? await posterReady(performance.now() + COMMIT_TIMEOUT_MS) : null
    if (!opening && leaving) {
      if (reapplyPendingScroll()) await tick()
      incoming = linkedCover(leaving)
      if (!incoming) {
        await tick()
        reapplyPendingScroll()
        incoming = linkedCover(leaving)
      }
    }
    const flight = incoming && token === navToken ? flyCover(from, incoming) : null
    if (flight) {
      await Promise.race([flight.decoded, tick(100)])
      // The flight's copy starts on the same spot, so the held one can go in the same frame.
      release(false)
      flight.start()
    } else release(true)
  }
  if (settled) requestAnimationFrame(() => requestAnimationFrame(() => unsettleLayout(settled)))
}

/**
 * Hides the cover the flight will land on while the held copy waits, so the new page doesn't show
 * the same cover twice before the flight hides its target. The page that holds it may not have
 * rendered yet, so covers are marked as they arrive. Marks rather than a `<style>`: adding one, and
 * removing it, restyled the whole page in Safari, 230 to 250 ms each time on a library of 550.
 * Returns its removal; it also lifts itself in case the flight never starts.
 */
function hideLanding(opening: string | null, leaving: string | null): () => void {
  const root = document.documentElement
  if (opening) {
    root.dataset.coverLanding = ''
    const show = () => {
      window.clearTimeout(timer)
      delete root.dataset.coverLanding
    }
    const timer = window.setTimeout(show, 1500)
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
  const timer = window.setTimeout(show, 1500)
  return show
}

/** Removes the held cover, while there is one. */
let releaseHeld: ((fade: boolean) => void) | null = null

/**
 * Without a view transition the old page is gone the moment the route changes, so a copy of the cover
 * stays where it was until the new page has somewhere for it to fly. Returns its removal, which the
 * next page change calls if this one never got that far.
 */
function holdCover(
  snapshot: CoverSnapshot,
  opening: string | null,
  leaving: string | null,
): (fade: boolean) => void {
  if (!snapshot.src) return () => {}
  const at = snapshot.rect
  const held = document.createElement('img')
  held.className = 'cover-ghost'
  held.src = snapshot.src
  held.alt = ''
  Object.assign(held.style, {
    position: 'fixed',
    left: `${at.left}px`,
    top: `${at.top}px`,
    width: `${at.width}px`,
    height: `${at.height}px`,
    borderRadius: snapshot.borderRadius,
  })
  document.body.append(held)
  const showLanding = hideLanding(opening, leaving)
  const release = (fade: boolean) => {
    if (releaseHeld !== release) return
    releaseHeld = null
    showLanding()
    if (!fade) return held.remove()
    const removeHeld = () => held.remove()
    held.animate([{ opacity: 1 }, { opacity: 0 }], { duration: pacedMs(DUR.base), easing: EASE_MOVE_CSS }).finished.then(removeHeld, removeHeld)
  }
  releaseHeld = release
  return release
}

const listen = appHistory.listen
appHistory.listen = (listener) =>
  listen((update) => {
    const token = ++navToken
    const from = shownPath
    const to = update.location.pathname
    shownPath = to
    // Another tab may have flipped "Faster animations" since; the fade's length in theme.css keys off it.
    syncMotionPace()
    if (from === to || (isReader(from) && isReader(to)) || (isDiscover(from) && isDiscover(to)) || disabled()) {
      try {
        activeTransition?.skipTransition()
      } catch {
        // Already settled.
      }
      activeTransition = null
      listener(update)
      return
    }
    releaseHeld?.(true)
    const opening = seriesId(to)
    const leaving = seriesId(from)
    const morph = motionEnabled('coverMorph')
    const remembered = morph && opening ? consumeRememberedCover(opening) : null
    if (!remembered) rememberedCover = null
    const outgoingEl = !morph || remembered ? null : opening ? clickedCover(opening) : leaving ? heroPoster() : null
    const outgoing = remembered ?? (outgoingEl ? snapshotCover(outgoingEl) : null)
    const fromRect = outgoing?.rect

    // WebKit's view transitions show the new page as a still rather than live, so nothing that moves in
    // the page during the cross-fade is seen: the flying cover sat still and jumped once the fade ended
    // (issue #150), and the drift came out as a jump. A page change with a flying cover takes the path
    // for browsers without the API, and the drift is left out of the cross-fade.
    if (!document.startViewTransition || (webkit && outgoing && fromRect)) {
      const release = outgoing && fromRect ? holdCover(outgoing, opening, leaving) : null
      listener(update)
      settle = () => {
        settle = null
        void reveal(fromRect, opening, leaving, release, token)
      }
      return
    }

    let flight: ReturnType<typeof flyCover> = null
    let settled = 0
    // Set once the browser skips the transition: a hidden tab, or another navigation cutting in. The
    // skip can land before the callback has built the flight, which would then never start or clear.
    let skipped = false
    // Set when the new page did not commit in time, so the transition plays on the old one.
    let late = false

    let releaseTint = () => {}
    const transition = document.startViewTransition(() => {
      // A newer navigation (including one that bypassed transitions) already committed; do not
      // replay this older route over it.
      if (token !== navToken) {
        skipped = true
        return
      }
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
        // when it does commit rather than popping in. Its cover was on screen until then, so it flies
        // from there.
        const timer = window.setTimeout(() => {
          late = true
          done()
          settle = () => {
            settle = null
            if (token !== navToken) return
            const release = outgoing ? holdCover(outgoing, opening, leaving) : null
            rise(true, !release)
            if (release) void reveal(fromRect, opening, leaving, release, token)
          }
        }, COMMIT_TIMEOUT_MS)
        settle = done
      })
      return committed.then(async () => {
        if (token !== navToken) {
          skipped = true
          return
        }
        if (late) return
        const needsCoverLayout = Boolean(outgoing && (opening || leaving))
        if (needsCoverLayout) settled = settleLayout()
        // Lets the commit's passive effects run first, ScrollMemory's restore among them, so the
        // new page is captured where it will sit.
        await tick()
        await pageDataReady(deadline)
        let incoming: HTMLElement | null = null
        if (outgoing && opening) incoming = await posterReady(deadline)
        else if (outgoing && leaving && token === navToken) {
          if (reapplyPendingScroll() && performance.now() < deadline) await tick()
          incoming = linkedCover(leaving)
          if (!incoming && token === navToken && performance.now() < deadline) {
            await tick()
            if (token === navToken && reapplyPendingScroll() && performance.now() < deadline) await tick()
            incoming = linkedCover(leaving)
          }
        }
        if (fromRect && incoming && !skipped && token === navToken) flight = flyCover(fromRect, incoming)
        // The flight's image, and the new cover's tint so it can ease in with the cross-fade.
        await Promise.race([
          Promise.all([flight?.decoded, tintSettled()]),
          tick(Math.max(0, deadline - performance.now())),
        ])
        if (flight) await Promise.race([flight.decoded, tick(DECODE_GRACE_MS)])
        if (skipped || token !== navToken) flight?.cancel()
      })
    })
    activeTransition = transition
    transition.ready.then(
      () => {
        if (token !== navToken) {
          flight?.cancel()
          releaseTint()
          return
        }
        // The drift starts with the cross-fade so the two land together.
        const go = () => {
          if (token !== navToken) return
          if (flight) flight.start()
          else if (!webkit && !late) rise(false)
          releaseTint()
        }
        if (fadeOnMainThread) holdFadeUntilCalm(go)
        else go()
      },
      () => {
        skipped = true
        flight?.cancel()
        releaseTint()
      },
    )
    const finishTransition = () => {
      if (activeTransition === transition) activeTransition = null
      releaseTint()
      // A couple of frames past the capture, so every rail has been laid out once and remembers it.
      if (settled) requestAnimationFrame(() => requestAnimationFrame(() => unsettleLayout(settled)))
    }
    transition.finished.then(finishTransition, finishTransition)
  })

/** Rendered inside the router: tells a pending transition the new route has committed. */
export function PageTransitionCommit() {
  const { key } = useLocation()
  useLayoutEffect(() => {
    settle?.()
  }, [key])
  return null
}
