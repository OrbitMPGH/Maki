import '../../styles/why-this-pick.css'
import type { MouseEvent, ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { plural } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import { recommendationStub, useSeriesDetail, type RecommendationItem } from '../../api/hooks'
import { useReadTracking } from '../../api/reader'
import { useLibraryCoverLookup } from '../../api/seriesLookup'
import { useLabel } from '../../i18n-context'
import { useGlossaryOptions } from '../../lib/glossary/useGlossary'
import { IconCompass, IconTag, type Icon } from '../../lib/icons'
import { rememberCoverFlight } from '../../lib/pageTransition'
import { GENRE_LABELS } from '../CatalogueFilters'
import { Panel } from '../ui/Panel'
import { PanelTitle } from '../ui/PanelTitle'
import { TagChips } from '../ui/TagChip'
import { Thumb } from '../ui/Thumb'
import { GlossedChip } from './GlossedChip'
import type { WhyParts, WhySeries } from './whyParts'

/** Why Maki suggests the title the window shows. Drawn from the card alone, so it is there at once and never grows. */
export function WhyThisPick({
  why,
  seriesIdFor,
  onLeave,
  onOpen,
}: {
  why: WhyParts
  seriesIdFor: (item: RecommendationItem) => number | null
  /** Closes the window before a cover leads to the series page. */
  onLeave: () => void
  /** Shows a series the library doesn't have in this window. */
  onOpen: (item: RecommendationItem) => void
}) {
  const label = useLabel()
  const glossary = useGlossaryOptions()
  return (
    <Panel className="why-pick">
      <PanelTitle order={2} icon={IconCompass}>
        <Trans>Why this pick</Trans>
      </PanelTitle>
      <div className="why-pick-parts">
        {why.series.map((series) => (
          <CloseSeries
            key={series.id ?? series.title}
            series={series}
            ownedId={series.id ? seriesIdFor(recommendationStub(series.id)) : null}
            onLeave={onLeave}
            onOpen={onOpen}
          />
        ))}
        {why.shared.length > 0 && (
          <Part Glyph={IconTag} title={<Trans>Shares what you like</Trans>}>
            <TagChips>
              {why.shared.map(({ name, genre }) => (
                <GlossedChip
                  key={name}
                  size="sm"
                  name={name}
                  label={genre ? label(GENRE_LABELS[name] ?? name) : name}
                  options={glossary}
                />
              ))}
            </TagChips>
          </Part>
        )}
        {why.readers && (
          <Part Glyph={why.readers.Glyph} title={why.readers.text}>
            {why.readers.note && <span className="why-pick-note">{why.readers.note}</span>}
          </Part>
        )}
      </div>
    </Panel>
  )
}

function Part({ Glyph, title, children }: { Glyph: Icon; title: ReactNode; children?: ReactNode }) {
  return (
    <div className="why-pick-part">
      <Glyph size={16} aria-hidden />
      <div className="why-pick-text">
        <span className="why-pick-title">{title}</span>
        {children}
      </div>
    </div>
  )
}

function CloseSeries({
  series,
  ownedId,
  onLeave,
  onOpen,
}: {
  series: WhySeries
  ownedId: number | null
  onLeave: () => void
  onOpen: (item: RecommendationItem) => void
}) {
  const { t } = useLingui()
  const coverFor = useLibraryCoverLookup()
  const { id, title, thumb } = series
  const cover = coverFor(id) ?? thumb
  const picture = <Thumb src={cover} width={40} data-series-cover={ownedId ?? undefined} />
  return (
    <Part Glyph={series.Glyph} title={series.text}>
      {ownedId != null && <Progress seriesId={ownedId} />}
      {ownedId != null ? (
        <Link
          className="why-pick-cover"
          to={`/series/${ownedId}`}
          aria-label={t`View ${title}`}
          onClick={(e: MouseEvent<HTMLAnchorElement>) => {
            // A new tab leaves the window where it is.
            if (e.metaKey || e.ctrlKey || e.shiftKey) return
            rememberCoverFlight(ownedId, e.currentTarget)
            onLeave()
          }}
        >
          {picture}
        </Link>
      ) : id && cover ? (
        <button
          type="button"
          className="why-pick-cover"
          aria-label={t`View ${title}`}
          onClick={() => onOpen({ ...recommendationStub(id), title, coverUrl: cover, thumbUrl: cover })}
        >
          {picture}
        </button>
      ) : null}
    </Part>
  )
}

/** How far the reader is in one of their series. Its line stands empty until that is known, so nothing moves. */
function Progress({ seriesId }: { seriesId: number }) {
  const { data: series } = useSeriesDetail(seriesId)
  const tracked = useReadTracking()
  const readCount = tracked ? (series?.readChapterCount ?? 0) : 0
  return (
    <span className="why-pick-note">
      {series && (
        <span className="mv-fade">
          {tracked && series.finished ? (
            <Trans>You finished it</Trans>
          ) : readCount > 0 ? (
            plural(readCount, { one: '# chapter read', other: '# chapters read' })
          ) : (
            <Trans>In your library</Trans>
          )}
        </span>
      )}
    </span>
  )
}
