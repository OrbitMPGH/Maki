import { useCallback, useRef, useState, type CSSProperties } from 'react'
import { useElementSize } from '@mantine/hooks'
import { useLingui } from '@lingui/react/macro'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, pacedMs } from '../../lib/motion'
import { useLinger } from './useLinger'

/** Below this many pixels per page the segments touch instead of being split by gaps. */
const MIN_SEGMENT_WITH_GAP = 6
const PREVIEW_HALF_WIDTH = 64
const MAX_CACHED_THUMBS = 256

const decodedThumbs = new Set<string>()
function markThumbDecoded(src: string) {
  if (decodedThumbs.has(src)) return
  if (decodedThumbs.size >= MAX_CACHED_THUMBS) {
    const oldest = decodedThumbs.values().next().value
    if (oldest !== undefined) decodedThumbs.delete(oldest)
  }
  decodedThumbs.add(src)
}

/**
 * Cross-fades newly decoded thumbnails over a calm dark surface (or the previous decoded frame
 * while scrubbing fast) so uncached pages never flash a harsh black box.
 */
function ScrubThumb({ src }: { src: string | undefined }) {
  const [settled, setSettled] = useState<string | null>(() => (src && decodedThumbs.has(src) ? src : null))
  const [readySrc, setReadySrc] = useState<string | null>(() => (src && decodedThumbs.has(src) ? src : null))

  const markLoaded = useCallback((url: string, img: HTMLImageElement) => {
    markThumbDecoded(url)
    setReadySrc(url)
    setSettled(url)
    if (img.decode) void img.decode().catch(() => {})
  }, [])

  const setRef = useCallback(
    (img: HTMLImageElement | null) => {
      if (src && img?.complete && img.naturalWidth > 0) markLoaded(src, img)
    },
    [src, markLoaded],
  )

  const currentReady = Boolean(src && (readySrc === src || decodedThumbs.has(src)))
  if (src && currentReady && settled !== src) setSettled(src)

  return (
    <div className="reader-scrub-preview-frame">
      {settled && settled !== src && (
        <img className="reader-scrub-preview-prev" src={settled} alt="" decoding="async" draggable={false} />
      )}
      {src && (
        <img
          key={src}
          ref={setRef}
          className="reader-scrub-preview-img"
          data-loaded={currentReady || undefined}
          src={src}
          alt=""
          decoding="async"
          draggable={false}
          onLoad={(event) => markLoaded(src, event.currentTarget)}
        />
      )}
    </div>
  )
}

export interface PageScrubberProps {
  /** Segments shown: the pages from `first` on that the reader shows. */
  count: number
  /** The chapter index of the first segment, past any credit pages left out. Every other index here is the chapter's. */
  first?: number
  /** The first page on screen. */
  page: number
  /** The last page on screen; every segment up to it is lit. */
  shownTo: number
  rtl: boolean
  onSeek: (page: number) => void
  /** Pages the server has upscaled; the ones ahead are marked like a video's buffer. */
  enhanced?: ReadonlySet<number>
  /** Pages the server is upscaling right now; the ones ahead pulse. */
  upscaling?: ReadonlySet<number>
  /** Pages carrying at least one note; each gets a dot above its segment. */
  noted?: ReadonlySet<number>
  /** Bookmarked pages; each gets a flag above its segment. */
  bookmarked?: ReadonlySet<number>
  /** Thumbnail URL per page, shown above the segment under the pointer. */
  thumbs: string[]
}

/**
 * The chapter as a row of segments, one per page, lit up to the page on screen. Hovering shows a
 * page's thumbnail; pressing and dragging scrubs, and the page changes on release. In right-to-left
 * reading page 1 is the rightmost segment.
 */
export default function PageScrubber({
  count,
  first = 0,
  page: pageIndex,
  shownTo: shownToIndex,
  rtl,
  onSeek,
  enhanced,
  upscaling,
  noted,
  bookmarked,
  thumbs,
}: PageScrubberProps) {
  const { t } = useLingui()
  const { ref, width } = useElementSize()
  const track = useRef<HTMLDivElement>(null)
  const [hover, setHover] = useState<number | null>(null)
  const [drag, setDrag] = useState<number | null>(null)
  const [pointerX, setPointerX] = useState<number | null>(null)
  const [lastPreview, setLastPreview] = useState<{ page: number; x: number } | null>(null)
  // Segments count from the first page shown; the chapter's own index is `first` plus the segment.
  const page = pageIndex - first
  const shownTo = shownToIndex - first

  const pageAt = (clientX: number) => {
    const rect = track.current?.getBoundingClientRect()
    if (!rect || rect.width === 0) return page
    const slot = Math.min(count - 1, Math.max(0, Math.floor(((clientX - rect.left) / rect.width) * count)))
    return rtl ? count - 1 - slot : slot
  }
  const trackXAt = (clientX: number): number | null => {
    const rect = track.current?.getBoundingClientRect()
    if (!rect || rect.width === 0) return null
    const raw = Math.min(rect.width, Math.max(0, clientX - rect.left))
    const min = PREVIEW_HALF_WIDTH + 8 - rect.left
    const max = window.innerWidth - PREVIEW_HALF_WIDTH - 8 - rect.left
    return min <= max ? Math.min(max, Math.max(min, raw)) : raw
  }
  const seek = (target: number) => onSeek(first + Math.min(count - 1, Math.max(0, target)))

  const onKeyDown = (event: React.KeyboardEvent) => {
    const forward = rtl ? 'ArrowLeft' : 'ArrowRight'
    const back = rtl ? 'ArrowRight' : 'ArrowLeft'
    const target =
      event.key === forward ? shownTo + 1
      : event.key === back ? page - 1
      : event.key === 'Home' ? 0
      : event.key === 'End' ? count - 1
      : null
    if (target === null) return
    // The reader's own key handler skips anything already handled, so the page turns once.
    event.preventDefault()
    seek(target)
  }

  const from = drag ?? page
  const to = drag ?? shownTo
  const shown = hover ?? drag
  const fallbackX = shown !== null && width > 0 ? (((rtl ? count - 1 - shown : shown) + 0.5) / Math.max(1, count)) * width : 0
  const activeX = pointerX ?? fallbackX
  if (shown !== null && (lastPreview === null || lastPreview.page !== shown || lastPreview.x !== activeX)) {
    setLastPreview({ page: shown, x: activeX })
  }
  const previewMounted = useLinger(shown !== null, reduceMotion() ? 0 : pacedMs(DUR.fast))
  const preview = shown !== null ? { page: shown, x: activeX } : lastPreview

  return (
    <div
      ref={ref}
      className="reader-scrub"
      data-gaps={count > 0 && width / count >= MIN_SEGMENT_WITH_GAP ? true : undefined}
      role="slider"
      tabIndex={0}
      aria-label={t`Page`}
      aria-orientation="horizontal"
      aria-valuemin={1}
      aria-valuemax={Math.max(1, count)}
      aria-valuenow={page + 1}
      aria-valuetext={t`Page ${page + 1} of ${count}`}
      onKeyDown={onKeyDown}
      onPointerDown={(event) => {
        if (event.button !== 0 || count === 0) return
        event.currentTarget.setPointerCapture(event.pointerId)
        setDrag(pageAt(event.clientX))
        const x = trackXAt(event.clientX)
        if (x !== null) setPointerX(x)
      }}
      onPointerMove={(event) => {
        const at = pageAt(event.clientX)
        if (drag !== null) setDrag(at)
        if (drag !== null || event.pointerType === 'mouse') {
          setHover(at)
          const x = trackXAt(event.clientX)
          if (x !== null) setPointerX(x)
        }
      }}
      onPointerUp={(event) => {
        if (drag !== null) seek(pageAt(event.clientX))
        setDrag(null)
        if (event.pointerType !== 'mouse') setHover(null)
      }}
      onPointerCancel={() => {
        setDrag(null)
        setHover(null)
      }}
      onPointerLeave={() => {
        if (drag === null) setHover(null)
      }}
    >
      <div ref={track} className="reader-scrub-track" data-rtl={rtl || undefined}>
        {Array.from({ length: count }, (_, index) => (
          <span
            key={index}
            className="reader-scrub-segment"
            data-lit={index <= to || undefined}
            data-current={(index >= from && index <= to) || undefined}
            data-ready={(index > to && enhanced?.has(first + index)) || undefined}
            data-upscaling={(index > to && upscaling?.has(first + index)) || undefined}
            data-hover={index === hover || undefined}
            data-noted={noted?.has(first + index) || undefined}
            data-bookmarked={bookmarked?.has(first + index) || undefined}
          />
        ))}
      </div>
      {previewMounted && preview !== null && (
        <div
          className="reader-scrub-preview-pos"
          style={{ '--reader-scrub-x': `${preview.x}px` } as CSSProperties}
          aria-hidden
        >
          <div className="reader-scrub-preview" data-leaving={shown === null || undefined}>
            {thumbs[first + preview.page] && <ScrubThumb src={thumbs[first + preview.page]} />}
            <span>
              {preview.page + 1} / {count}
            </span>
          </div>
        </div>
      )}
    </div>
  )
}
