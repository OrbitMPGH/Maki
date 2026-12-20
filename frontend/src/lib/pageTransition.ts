import { useLayoutEffect } from 'react'
import { UNSAFE_createBrowserHistory, useLocation } from 'react-router-dom'
import { holdTint, tintSettled } from './coverTint'
import { DUR, EASE_CSS, PAGE, pacedMs } from './motion'
import { motionEnabled, prefersReducedMotion, syncMotionPace } from './motionPrefs'
import { reapplyPendingScroll } from './navHistory'
import { pageScroller } from './pageScroll'

export const appHistory = UNSAFE_createBrowserHistory({ v5Compat: true })
const COMMIT_TIMEOUT_MS = 120
const disabled = () => !motionEnabled('pageTransitions') || prefersReducedMotion()
const isReader = (path: string) => path.startsWith('/read/')
const isDiscover = (path: string) => path === '/discover' || path.startsWith('/discover/')
const webkit = navigator.vendor === 'Apple Computer, Inc.'
const seriesId = (path: string) => /^\/series\/(\d+)\/?$/.exec(path)?.[1] ?? null
let shownPath = appHistory.location.pathname
let settle: (() => void) | null = null
let navToken = 0
let activeTransition: ViewTransition | null = null
let lastClick: { target: Element; at: number } | null = null
document.addEventListener('click', (e) => { lastClick = e.target instanceof Element ? { target: e.target, at: performance.now() } : null }, true)
interface CoverSnapshot { rect: DOMRect; src: string | null; borderRadius: string }
let rememberedCover: { id: string; el: HTMLElement; snapshot: CoverSnapshot; at: number } | null = null

function snapshotCover(cover: HTMLElement): CoverSnapshot | null {
  const rect = cover.getBoundingClientRect()
  if (rect.width <= 0 || rect.height <= 0) return null
  const img = cover instanceof HTMLImageElement ? cover : cover.querySelector('img')
  const src = img?.currentSrc || img?.src || null
  return { rect, src, borderRadius: getComputedStyle(cover).borderTopLeftRadius }
}

export function rememberCoverFlight(id: number | string, el: HTMLElement | null) {
  if (!el) return
  const cover = coverIn(el) ?? el
  const snapshot = snapshotCover(cover)
  if (!snapshot) return
  rememberedCover = { id: String(id), el: cover, snapshot, at: performance.now() }
}

export function rememberCoverNear(id: number | string, anchor: Element | null) {
  if (!anchor) return
  const key = String(id)
  for (let el: Element | null = anchor; el; el = el.parentElement) {
    const cover = visibleCover(coversFor(key, el))
    if (cover) { rememberCoverFlight(key, cover); return }
  }
}

function consumeRememberedCover(id: string): CoverSnapshot | null {
  const entry = rememberedCover
  rememberedCover = null
  if (!entry || entry.id !== id || performance.now() - entry.at > 1000) return null
  if (entry.el.isConnected && onScreen(entry.el)) { return snapshotCover(entry.el) ?? entry.snapshot }
  return entry.snapshot
}

function onScreen(el: Element): boolean {
  const r = el.getBoundingClientRect()
  return r.width > 0 && r.bottom > 0 && r.top < window.innerHeight && r.right > 0 && r.left < window.innerWidth
}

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

function heroPoster(): HTMLImageElement | null { return [...document.querySelectorAll<HTMLImageElement>('img.series-hero-poster')].find(onScreen) ?? null }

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
const tick = (ms = 0) => new Promise<void>((resolve) => setTimeout(resolve, ms))
let pageLoading: () => boolean = () => false
let subscribeLoading: ((onChange: () => void) => () => void) | null = null
export function holdCaptureWhile(loading: () => boolean, subscribe?: (onChange: () => void) => () => void) { pageLoading = loading; subscribeLoading = subscribe ?? null }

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
      const unsub = subscribeLoading!(() => { if (!pageLoading()) finish() })
      const timer = window.setTimeout(finish, remaining)
      if (!pageLoading()) finish()
    })
  } else { while (pageLoading() && performance.now() < deadline) await tick(16) }
  await tick()
}
const fadeOnMainThread = typeof CSS !== 'undefined' && CSS.supports('-moz-appearance', 'none')

function holdFadeUntilCalm(then: () => void) {
  const fades = (typeof document.getAnimations === 'function' ? document.getAnimations() : []).filter((a) =>
    (a.effect as KeyframeEffect | null)?.pseudoElement?.startsWith('::view-transition'),
  )
  for (const a of fades) a.pause()
  const deadline = performance.now() + 200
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

async function posterReady(deadline: number): Promise<HTMLImageElement | null> {
  while (performance.now() < deadline) {
    const img = heroPoster()
    if (img) { await Promise.race([img.decode().catch(() => {}), tick(deadline - performance.now())]); return img.complete ? img : null }
    await tick(16)
  }
  return null
}
let settling = 0
function settleLayout(): number { document.documentElement.dataset.pageSettling = ''; return ++settling }
function unsettleLayout(token: number) { if (token === settling) delete document.documentElement.dataset.pageSettling }

function rise(fade: boolean, drift = true) {
  const main = document.getElementById('main')
  if (!main) return
  const from: Keyframe = drift ? { transform: 'translateY(6px)' } : {}
  const to: Keyframe = drift ? { transform: 'none' } : {}
  if (fade) { from.opacity = 0; to.opacity = 1 }
  for (const el of main.children) { if (!el.classList.contains('cover-ghost')) el.animate([from, to], { duration: pacedMs(PAGE.rise), easing: EASE_CSS }) }
}
let anchors = 0
let anchorSet = false
function anchorIn(scroller: HTMLElement): () => void {
  if (anchors++ === 0 && getComputedStyle(scroller).position === 'static') { scroller.style.position = 'relative'; anchorSet = true }
  let released = false
  return () => {
    if (released) return
    released = true
    if (--anchors === 0 && anchorSet) { scroller.style.removeProperty('position'); anchorSet = false }
  }
}

function flyCover(from: DOMRect, target: HTMLElement): { decoded: Promise<unknown>; start: () => void; cancel: () => void } | null {
  const img = target instanceof HTMLImageElement ? target : target.querySelector('img')
  const src = img?.currentSrc || img?.src
  if (!src) return null
  const scroller = pageScroller()
  const host = scroller ?? document.body
  const unanchor = scroller ? anchorIn(scroller) : () => {}
  const origin = scroller
    ? (() => { const r = scroller.getBoundingClientRect(); return { left: r.left - scroller.scrollLeft, top: r.top - scroller.scrollTop } })()
    : { left: -window.scrollX, top: -window.scrollY }
  const to = target.getBoundingClientRect()
  const ghost = document.createElement('img')
  ghost.className = 'cover-ghost'
  ghost.src = src
  ghost.alt = ''
  Object.assign(ghost.style, {
    left: `${to.left - origin.left}px`, top: `${to.top - origin.top}px`, width: `${to.width}px`, height: `${to.height}px`,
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
    const cleanup = () => { ghost.remove(); unanchor() }
    ghost.animate([{ opacity: 1 }, { opacity: 0 }], { duration: pacedMs(DUR.base), easing: EASE_CSS }).finished.then(cleanup, cleanup)
  }
  return {
    decoded: ghost.decode().catch(() => {}),
    start: () => {
      ghost.style.transform = 'none'
      ghost.animate([{ transform: launch }, { transform: 'none' }], { duration: pacedMs(PAGE.coverFlight), easing: EASE_CSS }).finished.then(end, end)
    },
    cancel: () => { ghost.remove(); ended = true; target.style.removeProperty('visibility'); unanchor() },
  }
}

async function reveal(from: DOMRect | undefined, opening: string | null, leaving: string | null, release: ((fade: boolean) => void) | null) {
  const needsCoverLayout = Boolean(from && release)
  const settled = needsCoverLayout ? settleLayout() : 0
  await tick()
  if (from && release) {
    let incoming: HTMLElement | null = opening ? await posterReady(performance.now() + COMMIT_TIMEOUT_MS) : null
    if (!opening && leaving) {
      if (reapplyPendingScroll()) await tick()
      incoming = linkedCover(leaving)
      if (!incoming) { await tick(); reapplyPendingScroll(); incoming = linkedCover(leaving) }
    }
    const flight = incoming ? flyCover(from, incoming) : null
    if (flight) { await Promise.race([flight.decoded, tick(100)]); release(false); flight.start() } else release(true)
  }
  if (settled) requestAnimationFrame(() => requestAnimationFrame(() => unsettleLayout(settled)))
}

function hideLanding(opening: string | null, leaving: string | null): () => void {
  const id = opening ?? leaving
  if (!id) return () => {}
  const style = document.createElement('style')
  style.textContent = opening
    ? 'img.series-hero-poster{visibility:hidden}'
    : `:is(a[href="/series/${id}"],a[href^="/series/${id}?"],a[href^="/series/${id}#"],[data-series-cover="${id}"]) img{visibility:hidden}`
  document.head.append(style)
  const timer = window.setTimeout(() => style.remove(), 1500)
  return () => { window.clearTimeout(timer); style.remove() }
}

function holdCover(snapshot: CoverSnapshot, opening: string | null, leaving: string | null): (fade: boolean) => void {
  if (!snapshot.src) return () => {}
  const at = snapshot.rect
  const held = document.createElement('img')
  held.className = 'cover-ghost'
  held.src = snapshot.src
  held.alt = ''
  Object.assign(held.style, { position: 'fixed', left: `${at.left}px`, top: `${at.top}px`, width: `${at.width}px`, height: `${at.height}px`, borderRadius: snapshot.borderRadius })
  document.body.append(held)
  const showLanding = hideLanding(opening, leaving)
  return (fade) => {
    showLanding()
    if (!fade) return held.remove()
    const removeHeld = () => held.remove()
    held.animate([{ opacity: 1 }, { opacity: 0 }], { duration: pacedMs(DUR.base), easing: EASE_CSS }).finished.then(removeHeld, removeHeld)
  }
}
const listen = appHistory.listen
appHistory.listen = (listener) =>
  listen((update) => {
    const token = ++navToken
    const from = shownPath
    const to = update.location.pathname
    shownPath = to
    syncMotionPace()
    if (from === to || (isReader(from) && isReader(to)) || (isDiscover(from) && isDiscover(to)) || disabled()) {
      try { activeTransition?.skipTransition() } catch {
        // Already settled.
      }
      activeTransition = null
      listener(update)
      return
    }
    const opening = seriesId(to)
    const leaving = seriesId(from)
    const morph = motionEnabled('coverMorph')
    const remembered = morph && opening ? consumeRememberedCover(opening) : null
    if (!remembered) rememberedCover = null
    const outgoingEl = !morph || remembered ? null : opening ? clickedCover(opening) : leaving ? heroPoster() : null
    const outgoing = remembered ?? (outgoingEl ? snapshotCover(outgoingEl) : null)
    const fromRect = outgoing?.rect
    if (!document.startViewTransition || (webkit && outgoing && fromRect)) {
      const release = outgoing && fromRect ? holdCover(outgoing, opening, leaving) : null
      listener(update)
      settle = () => { settle = null; void reveal(fromRect, opening, leaving, release) }
      return
    }
    let flight: ReturnType<typeof flyCover> = null
    let settled = 0
    let skipped = false
    let releaseTint = () => {}
    const transition = document.startViewTransition(() => {
      if (token !== navToken) { skipped = true; return }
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
        const timer = window.setTimeout(() => {
          done()
          settle = () => {
            settle = null
            if (token === navToken) rise(true)
          }
        }, COMMIT_TIMEOUT_MS)
        settle = done
      })
      return committed.then(async () => {
        if (token !== navToken) { skipped = true; return }
        const needsCoverLayout = Boolean(outgoing && (opening || leaving))
        if (needsCoverLayout) settled = settleLayout()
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
        await Promise.race([Promise.all([flight?.decoded, tintSettled()]), tick(Math.max(0, deadline - performance.now()))])
        if (skipped || token !== navToken) flight?.cancel()
      })
    })
    activeTransition = transition
    transition.ready.then(
      () => {
        if (token !== navToken) { flight?.cancel(); releaseTint(); return }
        const go = () => {
          if (token !== navToken) return
          if (flight) flight.start()
          else if (!webkit) rise(false)
          releaseTint()
        }
        if (fadeOnMainThread) holdFadeUntilCalm(go)
        else go()
      },
      () => { skipped = true; flight?.cancel(); releaseTint() },
    )
    const finishTransition = () => {
      if (activeTransition === transition) activeTransition = null
      releaseTint()
      if (settled) requestAnimationFrame(() => requestAnimationFrame(() => unsettleLayout(settled)))
    }
    transition.finished.then(finishTransition, finishTransition)
  })

export function PageTransitionCommit() { const { key } = useLocation(); useLayoutEffect(() => { settle?.() }, [key]); return null }
