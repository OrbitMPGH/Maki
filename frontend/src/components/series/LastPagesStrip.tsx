import { type CSSProperties, type Ref, useCallback, useEffect, useRef, useState } from 'react'
import { Link } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconEyeOff } from '../../lib/icons'
import { pageUrlNow, readerPageHref, type LastPagesDto } from '../../api/reader'
import { serverChapterLabel } from '../../format'
import { chapterShare } from './heroViews'
import { useLabel } from '../../i18n-context'
import { contentRatingVisual } from '../ui/status'
import { fadeInImage } from '../../lib/useImageReveal'

/**
 * The last pages read, newest first, each a link into the reader at that page. The page you stopped
 * on carries the ring. Once the strip crosses into an earlier chapter, tiles name the chapter too.
 *
 * A mature series shows its pages blurred, with no labels and nothing to tab to, until Show; that
 * lasts for this visit only. Blurring with `filter` is fine here: these are page thumbnails, and the
 * no-filter rule is for covers.
 */
export function LastPageTiles({
  data,
  rating,
  scroll,
  seriesId,
  revealed: controlledRevealed,
  onReveal,
  enlarged,
  originRef,
}: {
  data: LastPagesDto
  /** The series' content rating when it is mature (see `isMatureRating`), else null. */
  rating: string | null
  /** Home and the phone: a scroll-snapped row with fades on the side that has more. */
  scroll: boolean
  seriesId: number
  /** Optional controlled reveal state so a parent header can hide Enlarge while blurred. */
  revealed?: boolean
  onReveal?: () => void
  /** Hides the inline strip while the enlarged overlay holds it. */
  enlarged?: boolean
  /** Ref to the tiles row for animating the enlarged overlay from its box. */
  originRef?: Ref<HTMLDivElement>
}) {
  const { t } = useLingui()
  const mature = rating !== null
  const [localRevealed, setLocalRevealed] = useState<number | null>(null)
  const revealed = controlledRevealed ?? localRevealed === seriesId
  const hidden = mature && !revealed
  const rowRef = useRef<HTMLDivElement | null>(null)
  const firstTile = useRef<HTMLAnchorElement>(null)

  const setRowNode = useCallback(
    (node: HTMLDivElement | null) => {
      rowRef.current = node
      if (typeof originRef === 'function') originRef(node)
      else if (originRef) originRef.current = node
    },
    [originRef],
  )

  const fades = useCallback(() => {
    const row = rowRef.current
    if (!row) return
    row.toggleAttribute('data-more-r', row.scrollWidth - row.clientWidth - row.scrollLeft > 4)
    row.toggleAttribute('data-more-l', row.scrollLeft > 4)
  }, [])
  useEffect(() => {
    const row = rowRef.current
    if (!row) return
    fades()
    const observer = new ResizeObserver(fades)
    observer.observe(row)
    return () => observer.disconnect()
  }, [fades, data])

  return (
    <div className="lp-row" data-mature={hidden || undefined} data-enlarged={enlarged || undefined}>
      <div ref={setRowNode} className="lp-tiles" data-scroll={scroll || undefined} onScroll={scroll ? fades : undefined}>
        {data.pages.map((p, i) => {
          const sameChapter = p.chapterId === data.chapterId
          const chapter = serverChapterLabel(p.chapterLabel, false)
          const pageNumber = p.page + 1
          const tile = sameChapter ? t`p. ${pageNumber}` : t`${chapter} · p. ${pageNumber}`
          const src = pageUrlNow(p.chapterId, p.page, true)
          return (
            <Link
              key={`${p.chapterId}-${p.page}`}
              ref={i === 0 ? firstTile : undefined}
              to={readerPageHref(p.chapterId, p.page)}
              className="pg"
              data-here={p.here || undefined}
              style={{ '--i': i } as CSSProperties}
              aria-label={t`Open ${chapter} at page ${pageNumber}`}
              tabIndex={hidden ? -1 : undefined}
              aria-hidden={hidden || undefined}
            >
              {src && <img {...fadeInImage} src={src} alt="" loading="lazy" decoding="async" />}
              <span className="pg-n tnum">{tile}</span>
            </Link>
          )
        })}
      </div>
      {hidden && (
        <PagesGate
          rating={rating}
          onShow={() => {
            if (onReveal) onReveal()
            else setLocalRevealed(seriesId)
            requestAnimationFrame(() => firstTile.current?.focus())
          }}
        />
      )}
    </div>
  )
}

/** "Erotica, pages hidden · Show" over a mature series' blurred pages. */
export function PagesGate({ rating, onShow }: { rating: string | null; onShow: () => void }) {
  const { t } = useLingui()
  const label = useLabel()
  const ratingVisual = contentRatingVisual(rating)
  const ratingName = ratingVisual ? label(ratingVisual.label) : t`Mature`
  return (
    <button type="button" className="pg-gate" onClick={onShow}>
      <IconEyeOff size={16} aria-hidden />
      <Trans>{ratingName}, pages hidden</Trans>
      <b>
        <Trans>Show</Trans>
      </b>
    </button>
  )
}

/**
 * "Ch. 142, page 17 of 44", or "Ch. 120 finished · Ch. 121 is next" once that chapter is done. A
 * strip's slices are not pages anyone counts, so it says how far in you are: "Ch. 11, 2% in".
 */
export function LastPagesWhere({ data, next }: { data: LastPagesDto; next: string | null }) {
  const chapter = serverChapterLabel(data.chapterLabel, false)
  const page = data.page + 1
  const pageCount = data.pageCount
  if (data.finished) {
    return next ? <Trans>{chapter} finished · {next} is next</Trans> : <Trans>{chapter} finished</Trans>
  }
  if (data.strip) {
    const share = chapterShare(data)
    return (
      <Trans>
        {chapter}, {share} in
      </Trans>
    )
  }
  return (
    <Trans>
      {chapter}, page {page} of {pageCount}
    </Trans>
  )
}
