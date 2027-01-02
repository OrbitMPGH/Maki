import { useRef } from 'react'
import { Button } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import type { DiscoverRail, RecommendationItem } from '../../api/hooks'
import { sectionSource } from '../../api/shortlist'
import { RecommendationCard, type OpenItem } from '../ui/DiscoverRail'
import { PanelTitle } from '../ui/PanelTitle'
import { Reflow } from '../ui/Reflow'
import { formatNumber } from '../../format'
import { DiscoverSeedStrip } from './DiscoverSeedStrip'
import { themeOf } from './discoverBrowse'

/** The most posters a theme card shows, on the widest card; CSS hides what doesn't fit one row. */
const SHOWN = 7

/**
 * "Another side of your library": each smaller theme on the reader's shelf as a card, side by
 * side, instead of a full rail per theme. A card names the theme, the reader's own series it came
 * from, and four picks; "Show all" opens the theme's expanded view.
 */
export function DiscoverThemeCards({
  rails,
  seriesIdFor,
  onOpen,
  onShowMore,
}: {
  rails: DiscoverRail[]
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpen: OpenItem
  onShowMore: (rail: DiscoverRail) => void
}) {
  const { t } = useLingui()
  return (
    <div className="discover-themes">
      {rails.map((rail) => {
        const theme = themeOf(rail)
        return (
          <section key={rail.key} className="discover-theme" aria-label={theme}>
            <div className="panel-title-row discover-theme-head">
              <PanelTitle className="discover-theme-title">{theme}</PanelTitle>
              <span className="discover-theme-count">{formatNumber(rail.items.length)}</span>
              <Button
                variant="subtle"
                size="xs"
                color="var(--ink-2)"
                className="discover-theme-more"
                onClick={() => onShowMore(rail)}
                aria-label={t`Show all in ${theme}`}
              >
                <Trans>Show all</Trans>
              </Button>
            </div>
            {rail.seedIds && rail.seedIds.length > 0 && (
              <DiscoverSeedStrip seedIds={rail.seedIds} label={t`From your library`} />
            )}
            <ThemePosters items={rail.items} seriesIdFor={seriesIdFor} onOpen={onOpen} />
          </section>
        )
      })}
    </div>
  )
}

function ThemePosters({
  items,
  seriesIdFor,
  onOpen,
}: {
  items: RecommendationItem[]
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpen: OpenItem
}) {
  const ref = useRef<HTMLDivElement>(null)
  return (
    <div ref={ref} className="discover-theme-grid">
      <Reflow within={ref} kind="card">
        {items.slice(0, SHOWN).map((item) => (
          <RecommendationCard
            key={item.providerId}
            item={item}
            inLibrarySeriesId={seriesIdFor(item)}
            onOpen={onOpen}
            reasonOverride={null}
            savedFrom={sectionSource('sideinterests')}
            reflow
          />
        ))}
      </Reflow>
    </div>
  )
}
