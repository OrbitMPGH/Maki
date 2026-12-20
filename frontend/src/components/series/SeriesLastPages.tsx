import { useRef, useState } from 'react'
import { Button } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconChevronUp, IconPhotoScan } from '../../lib/icons'
import { useLastPages } from '../../api/reader'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { isMatureRating, lastPagesHintDue, useLastPagesOpen } from './heroViews'
import { EnlargeLastPagesChip, LastPagesEnlarged, useLastPagesSurface } from './LastPagesEnlarged'
import { LastPageTiles, LastPagesWhere } from './LastPagesStrip'
import { LastPagesWindow } from './LastPagesWindow'

export function useSeriesLastPages(seriesId: number, contentRating: string | null | undefined, enabled: boolean) {
  const mature = isMatureRating(contentRating)
  const { data } = useLastPages(seriesId, enabled)
  const available = Boolean(data && data.pages.length > 0)
  const [remembered, setOpen] = useLastPagesOpen(seriesId, mature)
  const [hint, setHint] = useState(() => ({ seriesId, due: lastPagesHintDue(seriesId) }))
  if (hint.seriesId !== seriesId) setHint({ seriesId, due: lastPagesHintDue(seriesId) })
  const segment = useRef<HTMLButtonElement>(null)
  const stripId = `last-pages-${seriesId}`
  const open = available && remembered
  const toggle = (next: boolean) => {
    setOpen(next)
    if (next) {
      setHint({ seriesId, due: false })
      window.setTimeout(() => {
        const strip = document.getElementById(stripId)
        if (strip && strip.getBoundingClientRect().bottom > window.innerHeight) { strip.scrollIntoView({ behavior: scrollBehavior(), block: 'nearest' }) }
      }, 280)
    }
  }
  const close = () => { setOpen(false); segment.current?.focus() }
  return { data: data ?? null, available, open, toggle, close, hintDue: hint.due, rating: mature ? (contentRating ?? null) : null, segment, stripId }
}
export type SeriesLastPagesState = ReturnType<typeof useSeriesLastPages>

export function LastPagesSegment({ state }: { state: SeriesLastPagesState }) {
  const { t } = useLingui()
  const label = state.open ? t`Hide last pages` : t`Last pages`
  return (
    <Button
      ref={state.segment} size="md" radius="md" className="hero-pages-seg" aria-expanded={state.open} aria-controls={state.stripId}
      aria-label={label} data-tip={label} data-tip-delay={300} onClick={() => state.toggle(!state.open)}
      onKeyDown={(event) => {
        if (event.key === 'Escape' && state.open) { event.preventDefault(); state.toggle(false) }
      }}
    >
      <IconPhotoScan size={18} aria-hidden />
      {state.hintDue && !state.open && <span className="seg-dot" aria-hidden />}
    </Button>
  )
}

export function LastPagesPanel({ state, seriesId, next }:  { state: SeriesLastPagesState; seriesId: number; next: string | null }) {
  const { t } = useLingui()
  const surface = useLastPagesSurface(seriesId, state.rating)
  if (!state.data) return null
  return (
    <div className="dstrip">
      <div className="dstrip-head">
        <span className="dstrip-title">
          <IconPhotoScan size={16} aria-hidden />
          <Trans>Where you left off</Trans>
          <span className="dstrip-sub tnum"> <LastPagesWhere data={state.data} next={next} /> </span>
        </span>
        <div className="dstrip-actions">
          {surface.revealed && (<EnlargeLastPagesChip buttonRef={surface.enlargeBtnRef} onClick={surface.openEnlarged} />)}
          <button type="button" className="m-chip quiet" aria-label={t`Hide last pages`} onClick={state.close}><IconChevronUp size={13} aria-hidden /><Trans>Hide</Trans></button>
        </div>
      </div>
      {state.data.strip ? (
        <LastPagesWindow
          data={state.data} rating={state.rating} seriesId={seriesId} revealed={surface.revealed} onReveal={surface.reveal}
          enlarged={surface.enlarged} originRef={surface.originRef}
        />
      ) : (
        <LastPageTiles
          data={state.data} rating={state.rating} scroll seriesId={seriesId} revealed={surface.revealed} onReveal={surface.reveal}
          enlarged={surface.enlarged} originRef={surface.originRef}
        />
      )}
      {surface.enlarged && state.open && (<LastPagesEnlarged data={state.data} next={next} originRef={surface.originRef} onClose={surface.closeEnlarged} />)}
    </div>
  )
}
