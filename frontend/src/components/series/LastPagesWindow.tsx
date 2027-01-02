import { type CSSProperties, type KeyboardEvent, type MouseEvent, type Ref, useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { useLingui } from '@lingui/react/macro'
import { pageUrlNow, readerPageHref, type LastPagesDto } from '../../api/reader'
import { serverChapterLabel } from '../../format'
import { PagesGate } from './LastPagesStrip'

/** How much of the strip shows under the Here line, in px. */
const TAIL = 44
/** Slices loaded at once, from Here back; the older ones load as the window scrolls near them. */
const FIRST_SLICES = 3

/** The reader route that resumes where Last pages stopped: plain chapter for in-progress, last page for finished. */
export function lastPagesResumeHref(data: LastPagesDto): string {
  const here = data.pages.find((p) => p.here) ?? data.pages[0]
  return data.finished || !here ? readerPageHref(data.chapterId, data.page) : `/read/${data.chapterId}`
}

/**
 * Scrollable strip body shared by the inline webtoon window and the enlarged overlay: slices in
 * reading order, dashed chapter breaks, credit-banner clipping, lazy loading, and Here pinned near
 * the bottom until scrolled by hand.
 */
export function LastPagesStripScroll({
  data,
  tail = TAIL,
  className,
  winRef,
  tabIndex,
  ariaHidden,
  ariaLabel,
  role,
  autoFocusTarget,
  onSliceClick,
  onKeyDown,
}: {
  data: LastPagesDto
  tail?: number
  className: string
  winRef?: Ref<HTMLDivElement>
  tabIndex?: number
  ariaHidden?: boolean
  ariaLabel: string
  role?: 'link' | 'region'
  /** Where a focus trap around the window puts focus first. */
  autoFocusTarget?: boolean
  onSliceClick?: (chapterId: number, page: number) => void
  onKeyDown?: (event: KeyboardEvent<HTMLDivElement>) => void
}) {
  const { t } = useLingui()
  const innerWinRef = useRef<HTMLDivElement | null>(null)
  const flowRef = useRef<HTMLDivElement>(null)
  const hereRef = useRef<HTMLDivElement>(null)
  // The scrollTop the window last set itself; anything else is the reader scrolling by hand.
  const pinnedAt = useRef<number | null>(null)
  const byHand = useRef(false)

  const setWinNode = useCallback(
    (node: HTMLDivElement | null) => {
      innerWinRef.current = node
      if (typeof winRef === 'function') winRef(node)
      else if (winRef) winRef.current = node
    },
    [winRef],
  )

  const slices = useMemo(() => [...data.pages].reverse(), [data.pages])
  const here = slices.find((p) => p.here) ?? slices.at(-1)
  // Here sits where you stopped, or at the bottom of the page shown before a credit page you stopped on.
  const stoppedOn = here?.chapterId === data.chapterId && here.page === data.page
  const hereAt = here ? clippedShare(stoppedOn ? data.offset : 1, here.clipTop ?? 0, here.clipBottom ?? 0) : 0
  // `loading="lazy"` left slices scrolled into the window unloaded in testing, so it watches its own.
  const [loaded, setLoaded] = useState({ pages: data.pages, from: slices.length - FIRST_SLICES })
  const loadFrom = loaded.pages === data.pages ? loaded.from : slices.length - FIRST_SLICES

  const fades = useCallback(() => {
    const win = innerWinRef.current
    if (!win) return
    win.toggleAttribute('data-more-t', win.scrollTop > 4)
  }, [])

  useLayoutEffect(() => {
    const win = innerWinRef.current
    const flow = flowRef.current
    if (!win || !flow) return
    byHand.current = false
    const pin = () => {
      const line = hereRef.current
      if (!line) return
      // Use layout offsets instead of getBoundingClientRect so an ancestor transform scale (the
      // enlarged zoom animation) never shrinks the measured stop height and clips off the end.
      let stop = 0
      for (let el: HTMLElement | null = line; el && el !== flow; el = el.offsetParent as HTMLElement | null) {
        stop += el.offsetTop
      }
      // The strip ends a little under Here: what comes after it has not been read.
      flow.parentElement!.style.height = `${Math.ceil(stop + tail)}px`
      if (!byHand.current) {
        win.scrollTop = Math.max(0, stop + tail - win.clientHeight)
        pinnedAt.current = win.scrollTop
      }
      fades()
    }
    pin()
    const observer = new ResizeObserver(pin)
    observer.observe(flow)
    observer.observe(win)
    return () => observer.disconnect()
  }, [data, fades, tail])

  useLayoutEffect(() => {
    const win = innerWinRef.current
    if (!win || loadFrom <= 0) return
    const observer = new IntersectionObserver(
      (entries) => {
        const near = entries.filter((e) => e.isIntersecting).map((e) => Number((e.target as HTMLElement).dataset.i))
        if (near.length > 0) setLoaded({ pages: data.pages, from: Math.min(loadFrom, ...near) })
      },
      { root: win, rootMargin: '400px 0px' },
    )
    for (const slice of win.querySelectorAll<HTMLElement>('[data-slice]')) {
      if (Number(slice.dataset.i) < loadFrom) observer.observe(slice)
    }
    return () => observer.disconnect()
  }, [data.pages, loadFrom])

  const onScroll = () => {
    const win = innerWinRef.current
    if (win && pinnedAt.current !== null && Math.abs(win.scrollTop - pinnedAt.current) > 2) byHand.current = true
    fades()
  }
  const onClick = onSliceClick
    ? (event: MouseEvent<HTMLDivElement>) => {
        const slice = (event.target as HTMLElement).closest<HTMLElement>('[data-slice]')
        if (!slice) return
        onSliceClick(Number(slice.dataset.chapter), Number(slice.dataset.page))
      }
    : undefined

  return (
    <div
      ref={setWinNode}
      className={className}
      role={role}
      tabIndex={tabIndex}
      aria-hidden={ariaHidden}
      aria-label={ariaLabel}
      data-read={role === 'link' ? (data.finished ? `${data.chapterId}:${data.page}` : data.chapterId) : undefined}
      data-autofocus={autoFocusTarget || undefined}
      onScroll={onScroll}
      onClick={onClick}
      onKeyDown={onKeyDown}
    >
      <div className="lp-clip">
        <div ref={flowRef} className="lp-flow">
          {slices.map((p, i) => {
            const before = slices[i - 1]
            const starts = before ? before.chapterId !== p.chapterId : (p.first ?? p.page === 0)
            const clipTop = p.clipTop ?? 0
            const clipBottom = p.clipBottom ?? 0
            const clipped = clipTop > 0 || clipBottom > 0
            const src = i >= loadFrom ? pageUrlNow(p.chapterId, p.page) : null
            const isHere = p === here
            return (
              <div
                key={`${p.chapterId}-${p.page}`}
                className="lp-slice"
                data-slice
                data-i={i}
                data-chapter={p.chapterId}
                data-page={p.page}
                data-read={onSliceClick && !isHere ? `${p.chapterId}:${p.page}` : undefined}
                data-clip={clipped || undefined}
                style={clipped ? ({ '--ct': clipTop, '--cb': clipBottom } as CSSProperties) : undefined}
              >
                {src && (
                  <img
                    src={src}
                    alt=""
                    decoding="async"
                    draggable={false}
                    onLoad={(event) => {
                      const img = event.currentTarget
                      const slice = img.parentElement
                      if (!slice) return
                      if (clipped && img.naturalWidth > 0) slice.style.setProperty('--r', String(img.naturalHeight / img.naturalWidth))
                      slice.setAttribute('data-loaded', '')
                    }}
                  />
                )}
                {starts && (
                  <span className="lp-cut" aria-hidden>
                    <i>{serverChapterLabel(p.chapterLabel, false)}</i>
                  </span>
                )}
                {isHere && (
                  <div ref={hereRef} className="lp-here" style={{ top: `${hereAt * 100}%` }} aria-hidden>
                    <b>{t`Here`}</b>
                  </div>
                )}
              </div>
            )
          })}
        </div>
      </div>
    </div>
  )
}

/**
 * Last pages for a series read as one long strip: a single window onto the slices you read, joined
 * at full width in reading order and opened with the Here line near the bottom. A dashed line marks
 * where a chapter starts. Scrolling inside looks back; a click opens the reader at that slice, and
 * Enter (or a click on the slice you stopped in) resumes where you stopped.
 *
 * Draws the full page images, not the 200px thumbnails, which are too soft at this width. The window
 * pins Here as slices load until it is scrolled by hand.
 *
 * Credit pages the server left out never reach it; a banner fused into the first or last slice shown
 * is clipped off with negative margins once the image's shape is known, and Here is placed on what is left.
 *
 * A mature series is blurred with no way in until Show, as the tiles are, for this visit only.
 */
export function LastPagesWindow({
  data,
  rating,
  seriesId,
  revealed: controlledRevealed,
  onReveal,
  enlarged,
  originRef,
}: {
  data: LastPagesDto
  /** The series' content rating when it is mature (see `isMatureRating`), else null. */
  rating: string | null
  seriesId: number
  /** Optional controlled reveal state so a parent header can hide Enlarge while blurred. */
  revealed?: boolean
  onReveal?: () => void
  /** Hides the inline window while the enlarged overlay holds it. */
  enlarged?: boolean
  /** Ref to the window element for animating the enlarged overlay from its box. */
  originRef?: Ref<HTMLDivElement>
}) {
  const { t } = useLingui()
  const navigate = useNavigate()
  const [localRevealed, setLocalRevealed] = useState<number | null>(null)
  const revealed = controlledRevealed ?? localRevealed === seriesId
  const hidden = rating !== null && !revealed
  const winRef = useRef<HTMLDivElement | null>(null)

  const setWin = useCallback(
    (node: HTMLDivElement | null) => {
      winRef.current = node
      if (typeof originRef === 'function') originRef(node)
      else if (originRef) originRef.current = node
    },
    [originRef],
  )

  const here = data.pages.find((p) => p.here) ?? data.pages[0]
  const chapter = serverChapterLabel(data.chapterLabel, false)
  const hereHref = lastPagesResumeHref(data)
  const hrefOf = (chapterId: number, page: number) =>
    chapterId === here?.chapterId && page === here.page ? hereHref : readerPageHref(chapterId, page)

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.key !== 'Enter') return
    event.preventDefault()
    navigate(hereHref)
  }

  return (
    <div className="lp-row lp-win-row" data-mature={hidden || undefined} data-enlarged={enlarged || undefined}>
      <LastPagesStripScroll
        data={data}
        className="lp-win"
        winRef={setWin}
        role="link"
        tabIndex={hidden ? -1 : 0}
        ariaHidden={hidden || undefined}
        ariaLabel={t`Open ${chapter} where you stopped`}
        onSliceClick={(chapterId, page) => navigate(hrefOf(chapterId, page))}
        onKeyDown={onKeyDown}
      />
      {hidden && (
        <PagesGate
          rating={rating}
          onShow={() => {
            if (onReveal) onReveal()
            else setLocalRevealed(seriesId)
            requestAnimationFrame(() => winRef.current?.focus())
          }}
        />
      )}
    </div>
  )
}

/** Where a share of a page's full height lands on the part left once `top` and `bottom` are clipped off. */
function clippedShare(share: number, top: number, bottom: number): number {
  const left = 1 - top - bottom
  if (left <= 0) return share
  return Math.min(1, Math.max(0, (share - top) / left))
}
