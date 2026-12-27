import {
  type KeyboardEvent as ReactKeyboardEvent,
  type MouseEvent,
  type RefObject,
  useCallback,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
} from 'react'
import { Link } from 'react-router-dom'
import { FocusTrap, Portal } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconArrowsMaximize, IconBook, IconChevronLeft, IconChevronRight, IconPhotoScan, IconX } from '../../lib/icons'
import { pageUrlNow, readerPageHref, type LastPagesDto } from '../../api/reader'
import { serverChapterLabel } from '../../format'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_CSS, EASE_MOVE_CSS, MOVE, pacedMs } from '../../lib/motion'
import { pageScroller } from '../../lib/pageScroll'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { useModalHistory } from '../../lib/useModalHistory'
import { LastPagesWhere } from './LastPagesStrip'
import { LastPagesStripScroll, lastPagesResumeHref } from './LastPagesWindow'

/** Breathing room under the Here line in the taller enlarged strip view. */
const ENLARGED_TAIL = 96

/**
 * Shared reveal and enlarge state for a Last pages surface (series page or Home). Keeps mature
 * reveal per visit and resets both whenever the series changes.
 */
export function useLastPagesSurface(seriesId: number, rating: string | null) {
  const [revealedSeries, setRevealedSeries] = useState<number | null>(null)
  const [enlargedSeries, setEnlargedSeries] = useState<number | null>(null)
  const originRef = useRef<HTMLDivElement | null>(null)
  const enlargeBtnRef = useRef<HTMLButtonElement>(null)

  const revealed = rating === null || revealedSeries === seriesId
  const enlarged = revealed && enlargedSeries === seriesId

  const reveal = useCallback(() => setRevealedSeries(seriesId), [seriesId])
  const openEnlarged = useCallback(() => setEnlargedSeries(seriesId), [seriesId])
  const closeEnlarged = useCallback((refocus = true) => {
    setEnlargedSeries(null)
    if (refocus) requestAnimationFrame(() => enlargeBtnRef.current?.focus())
  }, [])

  return {
    revealed,
    enlarged,
    originRef,
    enlargeBtnRef,
    reveal,
    openEnlarged,
    closeEnlarged,
  }
}

/** Quiet header chip to open the enlarged Last pages view, matching Hide and Close beside it. */
export function EnlargeLastPagesChip({
  buttonRef,
  onClick,
}: {
  buttonRef?: RefObject<HTMLButtonElement | null>
  onClick: () => void
}) {
  const { t } = useLingui()
  return (
    <button
      ref={buttonRef}
      type="button"
      className="m-chip quiet"
      aria-label={t`Enlarge last pages`}
      onClick={onClick}
    >
      <IconArrowsMaximize size={13} aria-hidden />
      <Trans>Enlarge</Trans>
    </button>
  )
}

interface ElementKeyframe {
  transform: string
  clipPath: string
  opacity?: number
}

/**
 * Computes the transform + clip-path that places the enlarged webtoon stage pixel-for-pixel over
 * the inline `.lp-win`, anchored at the bottom where Here sits.
 */
function stripOriginKeyframe(origin: HTMLElement | null, stage: HTMLElement): ElementKeyframe | null {
  if (!origin || !origin.isConnected) return null
  const originRect = origin.getBoundingClientRect()
  const stageRect = stage.getBoundingClientRect()
  if (originRect.width <= 0 || originRect.height <= 0 || stageRect.width <= 0 || stageRect.height <= 0) return null
  if (originRect.bottom <= 0 || originRect.top >= window.innerHeight) return null

  const scx = stageRect.left + stageRect.width / 2
  const scy = stageRect.top + stageRect.height / 2
  const radius = parseFloat(getComputedStyle(origin).borderRadius) || 10
  // Cover the inline window without stretching the art, anchored at the bottom where Here sits.
  const s = Math.max(originRect.width / stageRect.width, originRect.height / stageRect.height)
  const dx = originRect.left + originRect.width / 2 - scx
  const dy = originRect.bottom - scy - (stageRect.height / 2) * s
  const insetTop = Math.max(0, stageRect.height - originRect.height / s)
  const insetX = Math.max(0, (stageRect.width - originRect.width / s) / 2)
  return {
    transform: `translate3d(${dx}px, ${dy}px, 0) scale(${s})`,
    clipPath: `inset(${insetTop}px ${insetX}px 0px ${insetX}px round ${Math.round(radius / s)}px)`,
  }
}

/**
 * Computes a per-page transform + clip-path placing each enlarged `.lpe-page` directly over its
 * matching inline `.pg` tile, clipped to the inline `.lp-tiles` viewport so partially-scrolled or
 * offscreen tiles never spill outside the strip during open or close.
 */
function pageOriginKeyframe(
  originRect: DOMRect,
  fromRect: DOMRect,
  toRect: DOMRect,
  radius: number,
): ElementKeyframe {
  const s = Math.max(0.1, fromRect.width / toRect.width, fromRect.height / toRect.height)
  const dx = fromRect.left + fromRect.width / 2 - (toRect.left + toRect.width / 2)
  const dy = fromRect.top + fromRect.height / 2 - (toRect.top + toRect.height / 2)

  // Base insets trim any aspect-ratio difference (e.g. a wide spread inside a 2:3 inline tile).
  const baseX = Math.max(0, (toRect.width - fromRect.width / s) / 2)
  const baseY = Math.max(0, (toRect.height - fromRect.height / s) / 2)

  // Extra insets clip any part of the inline tile that is scrolled outside `.lp-tiles`.
  const offscreen = fromRect.right <= originRect.left + 1 || fromRect.left >= originRect.right - 1
  const clipL = Math.max(0, (originRect.left - fromRect.left) / s)
  const clipR = Math.max(0, (fromRect.right - originRect.right) / s)
  const clipT = Math.max(0, (originRect.top - fromRect.top) / s)
  const clipB = Math.max(0, (fromRect.bottom - originRect.bottom) / s)

  return {
    transform: `translate3d(${dx}px, ${dy}px, 0) scale(${s})`,
    clipPath: `inset(${baseY + clipT}px ${baseX + clipR}px ${baseY + clipB}px ${baseX + clipL}px round ${Math.round(radius / s)}px)`,
    opacity: offscreen ? 0 : 1,
  }
}

/** Animate every paged `.lpe-page` between its inline `.pg` tile and its enlarged slot. */
function animatePagedTiles(
  origin: HTMLElement | null,
  track: HTMLElement | null,
  direction: 'open' | 'close',
): { animations: Animation[]; primary: Animation | null; cleanup: () => void } {
  if (!origin || !origin.isConnected || !track) return { animations: [], primary: null, cleanup: () => {} }
  const originRect = origin.getBoundingClientRect()
  if (originRect.width <= 0 || originRect.height <= 0 || originRect.bottom <= 0 || originRect.top >= window.innerHeight) {
    return { animations: [], primary: null, cleanup: () => {} }
  }
  const fromTiles = origin.querySelectorAll<HTMLElement>('.pg')
  const toTiles = track.querySelectorAll<HTMLElement>('.lpe-page')
  if (fromTiles.length === 0 || toTiles.length === 0) return { animations: [], primary: null, cleanup: () => {} }

  const count = Math.min(fromTiles.length, toTiles.length)
  const fromRects = Array.from({ length: count }, (_, i) => fromTiles[i].getBoundingClientRect())
  const toRects = Array.from({ length: count }, (_, i) => toTiles[i].getBoundingClientRect())
  const radius = parseFloat(getComputedStyle(fromTiles[0]).borderRadius) || 10
  const savedScroll = track.scrollLeft
  const inner = track.firstElementChild as HTMLElement | null

  // Let pages travel outside the track's horizontal scroll box while animating, preserving the
  // scrolled viewport position on close via a compensating translate on the inner row.
  track.setAttribute('data-animating', '')
  if (inner && savedScroll > 0) {
    inner.style.transform = `translate3d(${-savedScroll}px, 0, 0)`
  }

  const duration = pacedMs(direction === 'open' ? DUR.flight : DUR.slide)
  const fill: FillMode = direction === 'close' ? 'forwards' : 'none'
  const fullFrame: Keyframe = {
    transform: 'translate3d(0, 0, 0) scale(1)',
    clipPath: 'inset(0px 0px 0px 0px round 10px)',
    opacity: 1,
  }

  const animations: Animation[] = []
  for (let i = 0; i < count; i++) {
    const toRect = toRects[i]
    if (toRect.width <= 0 || toRect.height <= 0) continue
    const originFrame = pageOriginKeyframe(originRect, fromRects[i], toRect, radius)
    const frames: Keyframe[] =
      direction === 'open'
        ? [{ transform: originFrame.transform, clipPath: originFrame.clipPath, opacity: originFrame.opacity }, fullFrame]
        : [fullFrame, { transform: originFrame.transform, clipPath: originFrame.clipPath, opacity: originFrame.opacity }]
    animations.push(toTiles[i].animate(frames, { duration, easing: EASE_MOVE_CSS, fill }))
  }

  const cleanup = () => {
    track.removeAttribute('data-animating')
    if (inner) inner.style.transform = ''
  }

  return { animations, primary: animations[0] ?? null, cleanup }
}

/**
 * Near-fullscreen view of the last pages read, animated up from the inline strip or webtoon window
 * over a softly darkened backdrop of the app behind it. Manga pages scroll sideways at full
 * resolution; webtoon strips scroll vertically in the same continuous window.
 */
export function LastPagesEnlarged(props: {
  data: LastPagesDto
  next: string | null
  /** Ref to the inline tiles row or strip window to grow from and shrink back into. */
  originRef: RefObject<HTMLElement | null>
  /** Called once the overlay finishes closing. `refocus` is false when leaving into the reader. */
  onClose: (refocus?: boolean) => void
}) {
  // Mantine's Portal renders its children after its own mount effect, so keep the dialog hooks in a
  // child inside Portal where stage, track and dialog refs exist on first layout.
  return (
    <Portal>
      <LastPagesEnlargedDialog {...props} />
    </Portal>
  )
}

function LastPagesEnlargedDialog({
  data,
  next,
  originRef,
  onClose,
}: {
  data: LastPagesDto
  next: string | null
  originRef: RefObject<HTMLElement | null>
  onClose: (refocus?: boolean) => void
}) {
  const { t } = useLingui()
  const [closing, setClosing] = useState(false)
  const closingRef = useRef(false)
  const closeTimer = useRef<number | undefined>(undefined)
  const scrimRef = useRef<HTMLDivElement>(null)
  const barRef = useRef<HTMLDivElement>(null)
  const stageRef = useRef<HTMLDivElement>(null)
  const trackRef = useRef<HTMLDivElement>(null)
  const winRef = useRef<HTMLDivElement>(null)
  const animsRef = useRef<Animation[]>([])
  const trackCleanupRef = useRef<(() => void) | null>(null)
  const [moreLeft, setMoreLeft] = useState(false)
  const [moreRight, setMoreRight] = useState(false)

  const resumeHref = lastPagesResumeHref(data)
  const chapter = serverChapterLabel(data.chapterLabel, false)

  const cancelAnims = useCallback(() => {
    for (const anim of animsRef.current) anim.cancel()
    animsRef.current = []
    trackCleanupRef.current?.()
    trackCleanupRef.current = null
  }, [])

  const requestClose = useCallback(() => {
    if (closingRef.current) return
    closingRef.current = true
    cancelAnims()
    const stage = stageRef.current
    if (reduceMotion() || !stage || typeof stage.animate !== 'function') {
      onClose(true)
      return
    }
    setClosing(true)

    const scrim = scrimRef.current
    const bar = barRef.current
    const closeMs = pacedMs(DUR.slide)

    if (scrim) {
      animsRef.current.push(
        scrim.animate([{ opacity: 1 }, { opacity: 0 }], {
          duration: closeMs,
          easing: EASE_MOVE_CSS,
          fill: 'forwards',
        }),
      )
    }
    if (bar) {
      animsRef.current.push(
        bar.animate([{ opacity: 1 }, { opacity: 0 }], { duration: pacedMs(DUR.fast), easing: EASE_MOVE_CSS, fill: 'forwards' }),
      )
    }

    let primaryAnim: Animation | null = null
    if (!data.strip) {
      const paged = animatePagedTiles(originRef.current, trackRef.current, 'close')
      animsRef.current.push(...paged.animations)
      primaryAnim = paged.primary
    } else {
      const target = stripOriginKeyframe(originRef.current, stage)
      if (target) {
        primaryAnim = stage.animate(
          [
            { transform: 'translate3d(0, 0, 0) scale(1)', clipPath: 'inset(0px 0px 0px 0px round 10px)' },
            { transform: target.transform, clipPath: target.clipPath },
          ],
          { duration: closeMs, easing: EASE_MOVE_CSS, fill: 'forwards' },
        )
        animsRef.current.push(primaryAnim)
      }
    }

    if (!primaryAnim) {
      primaryAnim = stage.animate(
        [
          { transform: 'translate3d(0, 0, 0) scale(1)', opacity: 1 },
          { transform: `scale(${MOVE.open})`, opacity: 0 },
        ],
        { duration: closeMs, easing: EASE_MOVE_CSS, fill: 'forwards' },
      )
      animsRef.current.push(primaryAnim)
    }

    let settled = false
    const finish = () => {
      if (settled) return
      settled = true
      window.clearTimeout(closeTimer.current)
      onClose(true)
    }
    primaryAnim.onfinish = finish
    // Fallback only if the browser drops the animation finish callback.
    closeTimer.current = window.setTimeout(finish, closeMs + 350)
  }, [cancelAnims, data.strip, onClose, originRef])

  useEffect(
    () => () => {
      window.clearTimeout(closeTimer.current)
      cancelAnims()
    },
    [cancelAnims],
  )

  useModalHistory(true, requestClose)

  // Lock background scroll while the overlay is up.
  useEffect(() => {
    const target = pageScroller() ?? document.body
    const prev = target.style.overflow
    target.style.overflow = 'hidden'
    return () => {
      target.style.overflow = prev
    }
  }, [])

  // Grow from the inline strip or window on the first painted frame via Web Animations API.
  useLayoutEffect(() => {
    const stage = stageRef.current
    if (!stage || reduceMotion() || typeof stage.animate !== 'function') return

    const scrim = scrimRef.current
    const bar = barRef.current
    const openMs = pacedMs(DUR.flight)

    const running: Animation[] = []
    if (scrim) {
      running.push(scrim.animate([{ opacity: 0 }, { opacity: 1 }], { duration: openMs, easing: EASE_MOVE_CSS }))
    }
    if (bar) {
      running.push(
        bar.animate(
          [
            { opacity: 0, offset: 0, easing: EASE_MOVE_CSS },
            { translate: `0 ${-MOVE.rise}px`, offset: 0, easing: EASE_CSS },
            { opacity: 1, translate: '0 0' },
          ],
          // Once the pages have nearly landed.
          { duration: pacedMs(DUR.medium), delay: openMs * 0.6, fill: 'backwards' },
        ),
      )
    }

    let primary: Animation | null = null
    if (!data.strip) {
      const paged = animatePagedTiles(originRef.current, trackRef.current, 'open')
      running.push(...paged.animations)
      primary = paged.primary
      trackCleanupRef.current = paged.cleanup
      if (primary) {
        primary.onfinish = () => {
          paged.cleanup()
          if (trackCleanupRef.current === paged.cleanup) trackCleanupRef.current = null
        }
      }
    } else {
      const start = stripOriginKeyframe(originRef.current, stage)
      if (start) {
        primary = stage.animate(
          [
            { transform: start.transform, clipPath: start.clipPath },
            { transform: 'translate3d(0, 0, 0) scale(1)', clipPath: 'inset(0px 0px 0px 0px round 10px)' },
          ],
          { duration: openMs, easing: EASE_MOVE_CSS },
        )
        running.push(primary)
      }
    }

    if (!primary) {
      running.push(
        stage.animate(
          [
            { transform: `scale(${MOVE.open})`, opacity: 0 },
            { transform: 'translate3d(0, 0, 0) scale(1)', opacity: 1 },
          ],
          { duration: openMs, easing: EASE_MOVE_CSS },
        ),
      )
    }

    animsRef.current = running
    return () => {
      for (const anim of running) anim.cancel()
      trackCleanupRef.current?.()
      trackCleanupRef.current = null
    }
  }, [data.strip, originRef])

  // Put focus in the scroll surface so arrow keys and PageUp/PageDown work right away.
  useEffect(() => {
    const scroller = data.strip ? winRef.current : trackRef.current
    scroller?.focus({ preventScroll: true })
  }, [data.strip])

  // Track horizontal overflow for edge fades and nav buttons on paged series.
  const syncFades = useCallback(() => {
    const track = trackRef.current
    if (!track) return
    const left = track.scrollLeft > 4
    const right = track.scrollWidth - track.clientWidth - track.scrollLeft > 4
    track.toggleAttribute('data-more-l', left)
    track.toggleAttribute('data-more-r', right)
    setMoreLeft(left)
    setMoreRight(right)
  }, [])

  useEffect(() => {
    if (data.strip) return
    const track = trackRef.current
    if (!track) return
    syncFades()
    const observer = new ResizeObserver(syncFades)
    observer.observe(track)
    const inner = track.firstElementChild
    if (inner) observer.observe(inner)
    return () => observer.disconnect()
  }, [data.strip, data.pages, syncFades])

  // Translate vertical mouse wheel to sideways scrolling anywhere over the paged overlay.
  useEffect(() => {
    if (data.strip) return
    const onWheel = (event: WheelEvent) => {
      const track = trackRef.current
      if (!track || event.ctrlKey) return
      if (Math.abs(event.deltaY) <= Math.abs(event.deltaX)) return
      if (track.scrollWidth <= track.clientWidth + 1) return
      event.preventDefault()
      track.scrollLeft += event.deltaY
    }
    window.addEventListener('wheel', onWheel, { passive: false })
    return () => window.removeEventListener('wheel', onWheel)
  }, [data.strip])

  const scrollSideways = useCallback((dir: -1 | 1) => {
    const track = trackRef.current
    if (!track) return
    const page = track.querySelector<HTMLElement>('.lpe-page')
    const step = page ? page.offsetWidth + 16 : Math.max(320, Math.round(track.clientWidth * 0.72))
    track.scrollBy({ left: dir * step, behavior: scrollBehavior() })
  }, [])

  const onKeyDown = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      requestClose()
      return
    }
    if (data.strip) return
    const track = trackRef.current
    if (!track) return
    if (event.key === 'ArrowRight') {
      event.preventDefault()
      scrollSideways(1)
    } else if (event.key === 'ArrowLeft') {
      event.preventDefault()
      scrollSideways(-1)
    } else if (event.key === 'Home') {
      event.preventDefault()
      track.scrollTo({ left: 0, behavior: scrollBehavior() })
    } else if (event.key === 'End') {
      event.preventDefault()
      track.scrollTo({ left: track.scrollWidth, behavior: scrollBehavior() })
    }
  }

  const onBackdropClick = (event: MouseEvent<HTMLDivElement>) => {
    const target = event.target as HTMLElement
    if (target.closest('.lpe-bar, .lpe-page, .lpe-nav, .lpe-win')) return
    requestClose()
  }

  const leaveToReader = () => {
    closingRef.current = true
    window.clearTimeout(closeTimer.current)
    onClose(false)
  }

  return (
    <FocusTrap active={!closing}>
      <div
        className="lpe-backdrop"
        role="dialog"
        aria-modal="true"
        aria-label={t`Last pages`}
        data-state={closing ? 'closing' : 'open'}
        onClick={onBackdropClick}
        onKeyDown={onKeyDown}
      >
        <div ref={scrimRef} className="lpe-scrim" aria-hidden />
        <div ref={barRef} className="lpe-bar">
          <span className="lpe-title">
            <IconPhotoScan size={16} aria-hidden />
            <span className="lpe-where">
              <LastPagesWhere data={data} next={next} />
            </span>
          </span>
          <div className="lpe-bar-actions">
            <Link to={resumeHref} className="lpe-btn lpe-btn-read" onClick={leaveToReader}>
              <IconBook size={16} aria-hidden />
              <Trans>Open in reader</Trans>
            </Link>
            <button
              type="button"
              className="lpe-btn lpe-btn-close"
              aria-label={t`Close`}
              onClick={requestClose}
            >
              <IconX size={16} aria-hidden />
            </button>
          </div>
        </div>

        {data.strip ? (
          <div ref={stageRef} className="lpe-stage lpe-stage-strip">
            <LastPagesStripScroll
              data={data}
              tail={ENLARGED_TAIL}
              className="lpe-win"
              winRef={winRef}
              role="region"
              tabIndex={0}
              autoFocusTarget
              ariaLabel={t`Last pages of ${chapter}`}
            />
          </div>
        ) : (
          <div ref={stageRef} className="lpe-stage lpe-stage-paged">
            <div
              ref={trackRef}
              className="lpe-track"
              role="region"
              tabIndex={0}
              data-autofocus
              aria-label={t`Last pages of ${chapter}`}
              onScroll={syncFades}
            >
              <div className="lpe-track-inner">
                {data.pages.map((p, i) => {
                  const sameChapter = p.chapterId === data.chapterId
                  const pageChapter = serverChapterLabel(p.chapterLabel, false)
                  const pageNumber = p.page + 1
                  const badge = sameChapter ? t`p. ${pageNumber}` : t`${pageChapter} · p. ${pageNumber}`
                  const thumbSrc = pageUrlNow(p.chapterId, p.page, true)
                  const fullSrc = pageUrlNow(p.chapterId, p.page)
                  return (
                    <div
                      key={`${p.chapterId}-${p.page}`}
                      className="lpe-page"
                      data-here={p.here || undefined}
                    >
                      {thumbSrc && <img className="lpe-thumb" src={thumbSrc} alt="" draggable={false} aria-hidden />}
                      {fullSrc && (
                        <img
                          className="lpe-img"
                          src={fullSrc}
                          alt={t`${pageChapter}, page ${pageNumber}`}
                          loading={i < 4 ? 'eager' : 'lazy'}
                          decoding="async"
                          draggable={false}
                          onLoad={(event) => {
                            const img = event.currentTarget
                            const card = img.parentElement
                            if (!card) return
                            if (img.naturalWidth > 0 && img.naturalHeight > 0) {
                              card.style.setProperty('--ratio', String(img.naturalWidth / img.naturalHeight))
                            }
                            card.setAttribute('data-loaded', '')
                            syncFades()
                          }}
                        />
                      )}
                      <span className="pg-n">{badge}</span>
                      <Link
                        to={readerPageHref(p.chapterId, p.page)}
                        className="lpe-page-open"
                        aria-label={t`Open ${pageChapter} at page ${pageNumber}`}
                        data-tip={t`Open in reader`}
                        data-tip-delay={300}
                        onClick={leaveToReader}
                      >
                        <IconBook size={13} aria-hidden />
                      </Link>
                    </div>
                  )
                })}
              </div>
            </div>
          </div>
        )}
        {!data.strip && !closing && moreLeft && (
          <button
            type="button"
            className="lpe-nav lpe-nav-l"
            aria-label={t`Scroll left`}
            onClick={() => scrollSideways(-1)}
          >
            <IconChevronLeft size={20} aria-hidden />
          </button>
        )}
        {!data.strip && !closing && moreRight && (
          <button
            type="button"
            className="lpe-nav lpe-nav-r"
            aria-label={t`Scroll right`}
            onClick={() => scrollSideways(1)}
          >
            <IconChevronRight size={20} aria-hidden />
          </button>
        )}
      </div>
    </FocusTrap>
  )
}
