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

export function LastPageTiles({ data, rating, scroll, seriesId, revealed: controlledRevealed, onReveal, enlarged, originRef }:  {
  data: LastPagesDto; rating: string | null; scroll: boolean; seriesId: number; revealed?: boolean; onReveal?: () => void;
  enlarged?: boolean; originRef?: Ref<HTMLDivElement>;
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
              key={`${p.chapterId}-${p.page}`} ref={i === 0 ? firstTile : undefined} to={readerPageHref(p.chapterId, p.page)} className="pg" data-here={p.here || undefined}
              style={{ '--i': i } as CSSProperties} aria-label={t`Open ${chapter} at page ${pageNumber}`} tabIndex={hidden ? -1 : undefined} aria-hidden={hidden || undefined}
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

export function PagesGate({ rating, onShow }: { rating: string | null; onShow: () => void }) {
  const { t } = useLingui()
  const label = useLabel()
  const ratingVisual = contentRatingVisual(rating)
  const ratingName = ratingVisual ? label(ratingVisual.label) : t`Mature`
  return <button type="button" className="pg-gate" onClick={onShow}><IconEyeOff size={16} aria-hidden /><Trans>{ratingName}, pages hidden</Trans><b><Trans>Show</Trans></b></button>
}

export function LastPagesWhere({ data, next }: { data: LastPagesDto; next: string | null }) {
  const chapter = serverChapterLabel(data.chapterLabel, false)
  const page = data.page + 1
  const pageCount = data.pageCount
  if (data.finished) { return next ? <Trans>{chapter} finished · {next} is next</Trans> : <Trans>{chapter} finished</Trans> }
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
