import { Suspense, useRef, useState } from 'react'
import { Button } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconChevronUp, IconPhotoScan } from '../../lib/icons'
import { useLastPages } from '../../api/reader'
import { retryableLazy } from '../../lib/retryableLazy'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { LazyBoundary, notifyLazyLoadFailed } from '../LazyOverlay'
import { isMatureRating, lastPagesHintDue, useLastPagesOpen } from './heroViews'
import { EnlargeLastPagesChip, useLastPagesSurface } from './lastPagesSurface'
import { LastPageTiles, LastPagesWhere } from './LastPagesStrip'
import { LastPagesWindow } from './LastPagesWindow'

const LazyLastPagesEnlarged = retryableLazy(() =>
  import('./LastPagesEnlarged').then((m) => ({ default: m.LastPagesEnlarged })),
)

/**
 * The series page's Last pages: a segment joined to the Read button that opens a strip of the last
 * pages read under the title column. Nothing read, or nothing of it still on disk, and neither is
 * drawn, so a remembered "open" never leaves an empty strip.
 */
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
      // The strip opens under the fold on a short window; bring it into view once it has grown.
      window.setTimeout(() => {
        const strip = document.getElementById(stripId)
        if (strip && strip.getBoundingClientRect().bottom > window.innerHeight) {
          strip.scrollIntoView({ behavior: scrollBehavior(), block: 'nearest' })
        }
      }, 280)
    }
  }
  const close = () => {
    setOpen(false)
    segment.current?.focus()
  }

  return {
    data: data ?? null,
    available,
    open,
    toggle,
    close,
    hintDue: hint.due,
    rating: mature ? (contentRating ?? null) : null,
    segment,
    stripId,
  }
}

export type SeriesLastPagesState = ReturnType<typeof useSeriesLastPages>

/**
 * The pages segment on the Read button. Pink like the button it belongs to; the Download split
 * beside it is neutral with a caret, so the two never read as one control. A dot marks it on a
 * started series where it has never been opened.
 */
export function LastPagesSegment({ state }: { state: SeriesLastPagesState }) {
  const { t } = useLingui()
  const label = state.open ? t`Hide last pages` : t`Last pages`
  return (
    <Button
      ref={state.segment}
      size="md"
      radius="md"
      className="hero-pages-seg"
      aria-expanded={state.open}
      aria-controls={state.stripId}
      aria-label={label}
      data-tip={label}
      data-tip-delay={300}
      onClick={() => state.toggle(!state.open)}
      onKeyDown={(event) => {
        if (event.key === 'Escape' && state.open) {
          event.preventDefault()
          state.toggle(false)
        }
      }}
    >
      <IconPhotoScan size={18} aria-hidden />
      {state.hintDue && !state.open && <span className="seg-dot" aria-hidden />}
    </Button>
  )
}

/** The strip itself: a heading with where you stopped, a quiet Hide, and the tiles, or the window for a webtoon. */
export function LastPagesPanel({
  state,
  seriesId,
  next,
}: {
  state: SeriesLastPagesState
  seriesId: number
  /** The chapter Read opens, for "Ch. 120 finished · Ch. 121 is next". */
  next: string | null
}) {
  const { t } = useLingui()
  const surface = useLastPagesSurface(seriesId, state.rating)
  const [enlargedAttempt, setEnlargedAttempt] = useState(0)
  if (!state.data) return null
  return (
    <div className="dstrip">
      <div className="dstrip-head">
        <span className="dstrip-title">
          <IconPhotoScan size={16} aria-hidden />
          <Trans>Where you left off</Trans>
          <span className="dstrip-sub">
            <LastPagesWhere data={state.data} next={next} />
          </span>
        </span>
        <div className="dstrip-actions">
          {surface.revealed && (
            <EnlargeLastPagesChip
              buttonRef={surface.enlargeBtnRef}
              onPreload={LazyLastPagesEnlarged.preload}
              onClick={surface.openEnlarged}
            />
          )}
          <button type="button" className="m-chip quiet" aria-label={t`Hide last pages`} onClick={state.close}>
            <IconChevronUp size={13} aria-hidden />
            <Trans>Hide</Trans>
          </button>
        </div>
      </div>
      {state.data.strip ? (
        <LastPagesWindow
          data={state.data}
          rating={state.rating}
          seriesId={seriesId}
          revealed={surface.revealed}
          onReveal={surface.reveal}
          enlarged={surface.enlarged}
          originRef={surface.originRef}
        />
      ) : (
        <LastPageTiles
          data={state.data}
          rating={state.rating}
          scroll
          seriesId={seriesId}
          revealed={surface.revealed}
          onReveal={surface.reveal}
          enlarged={surface.enlarged}
          originRef={surface.originRef}
        />
      )}
      {surface.enlarged && state.open && (
        <LazyBoundary
          key={enlargedAttempt}
          onError={() => {
            LazyLastPagesEnlarged.reset()
            notifyLazyLoadFailed()
            setEnlargedAttempt((n) => n + 1)
            surface.closeEnlarged()
          }}
        >
          <Suspense fallback={null}>
            <LazyLastPagesEnlarged
              data={state.data}
              next={next}
              originRef={surface.originRef}
              onClose={surface.closeEnlarged}
            />
          </Suspense>
        </LazyBoundary>
      )}
    </div>
  )
}
