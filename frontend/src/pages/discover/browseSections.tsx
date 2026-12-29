import { memo } from 'react'
import { Button, Group, Skeleton, Stack, Text } from '@mantine/core'
import { useLingui as useLanguage } from '@lingui/react'
import { Trans, useLingui } from '@lingui/react/macro'
import { errorText } from '../../api/errorText'
import type { DiscoverRail, RecommendationItem } from '../../api/hooks'
import { sectionSource } from '../../api/shortlist'
import { DiscoverCatalogue } from '../../components/discover/DiscoverCatalogue'
import { DiscoverCatalogueWays } from '../../components/discover/DiscoverCatalogueWays'
import { DiscoverCohortColumns } from '../../components/discover/DiscoverCohortColumns'
import { DiscoverGenreWall, DiscoverGenreWallSkeleton } from '../../components/discover/DiscoverGenreWall'
import { DiscoverSeedStrip } from '../../components/discover/DiscoverSeedStrip'
import { DiscoverThemeCards } from '../../components/discover/DiscoverThemeCards'
import { DiscoverTrendingChart } from '../../components/discover/DiscoverTrendingChart'
import { PosterSkeletons } from '../../components/PosterSkeletons'
import { Callout } from '../../components/ui/Callout'
import { EngineRailRow, type OpenItem } from '../../components/ui/DiscoverRail'
import { EmptyState } from '../../components/ui/EmptyState'
import { RailSkeleton } from '../../components/ui/RailSkeleton'
import { SectionHeader } from '../../components/ui/SectionHeader'
import type { Density, DensityPref } from '../../components/ui/viewPrefs'
import {
  IconAlertTriangle,
  IconCompass,
  IconFlame,
  IconIntersect,
  IconLayoutGrid,
  IconLibrary,
  IconRefresh,
  IconUsers,
} from '../../lib/icons'
import { railSubtitle } from '../../lib/railSubtitle'
import { RailEndCard } from '../../components/ui/RailEndCard'

/*
 * The sections of the Browse tab, one component each. Every prop is a value or a stable function, so
 * opening a window or a full view draws none of them again.
 */

type SeriesIdFor = (item: RecommendationItem) => number | null

function ShowAll({ onClick }: { onClick: () => void }) {
  return (
    <Button variant="subtle" size="xs" onClick={onClick}>
      <Trans>Show all</Trans>
    </Button>
  )
}

export const RecentSection = memo(function RecentSection({
  rail,
  loading,
  items,
  itemsPending,
  seed,
  onSeed,
  seriesIdFor,
  onOpen,
  onShowAll,
}: {
  rail: DiscoverRail | null | undefined
  loading: boolean
  /** The rail's own titles, or those of the pressed seed. */
  items: RecommendationItem[]
  itemsPending: boolean
  seed: number | null
  onSeed: (seed: number | null) => void
  seriesIdFor: SeriesIdFor
  onOpen: OpenItem
  onShowAll: (rail: DiscoverRail) => void
}) {
  // The rail's shared reason and the subtitle are plain text, so a change of language has to draw this again.
  useLanguage()
  if (!rail) return loading ? <RailSkeleton engine title /> : null
  if (items.length === 0 && seed == null) return null
  return (
    <div>
      <SectionHeader
        icon={IconLibrary}
        title={rail.title}
        count={items.length}
        action={<ShowAll onClick={() => onShowAll({ ...rail, openSeed: seed })} />}
        chevron
      />
      {/* The covers of the series this was built from, with the server's prose subtitle as the
          fallback for a reader whose seeds no longer resolve to library rows. Pressing one
          narrows the rail to that series. */}
      {rail.seedIds && rail.seedIds.length > 0 ? (
        <DiscoverSeedStrip seedIds={rail.seedIds} selected={seed} onSelect={onSeed} />
      ) : (
        railSubtitle(rail) && (
          <Text c="var(--ink-3)" size="sm" mb="sm">
            {railSubtitle(rail)}
          </Text>
        )
      )}
      {itemsPending ? (
        <RailSkeleton engine />
      ) : (
        <EngineRailRow
          items={items}
          seriesIdFor={seriesIdFor}
          onOpen={onOpen}
          savedFrom={sectionSource('recent')}
          fromShelf={seed == null}
          end={<RailEndCard of={rail.title} items={items} onClick={() => onShowAll({ ...rail, openSeed: seed })} />}
        />
      )}
    </div>
  )
})

/** "Another side of your library": a card per smaller theme on the shelf. */
export const ThemesSection = memo(function ThemesSection({
  rails,
  loading,
  seriesIdFor,
  onOpen,
  onShowAll,
}: {
  rails: DiscoverRail[]
  loading: boolean
  seriesIdFor: SeriesIdFor
  onOpen: OpenItem
  onShowAll: (rail: DiscoverRail) => void
}) {
  const { t } = useLingui()
  if (rails.length === 0) return loading ? <RailSkeleton engine title /> : null
  return (
    <div>
      <SectionHeader icon={IconIntersect} title={t`Another side of your library`} />
      <DiscoverThemeCards rails={rails} seriesIdFor={seriesIdFor} onOpen={onOpen} onShowMore={onShowAll} />
    </div>
  )
})

export const ReaderGroupsSection = memo(function ReaderGroupsSection({
  rail,
  loading,
  seriesIdFor,
  onOpen,
  onShowAll,
}: {
  rail: DiscoverRail | null | undefined
  loading: boolean
  seriesIdFor: SeriesIdFor
  onOpen: OpenItem
  /** The group of readers to open on, null for every group. */
  onShowAll: (rail: DiscoverRail, cohort: number | null) => void
}) {
  if (!rail || rail.items.length === 0) return loading ? <RailSkeleton title /> : null
  return (
    <div>
      <SectionHeader
        icon={IconUsers}
        title={rail.title}
        count={rail.items.length}
        action={<ShowAll onClick={() => onShowAll(rail, null)} />}
        chevron
      />
      <DiscoverCohortColumns
        rail={rail}
        seriesIdFor={seriesIdFor}
        onOpen={onOpen}
        onSeeAll={(key) => onShowAll(rail, key)}
      />
    </div>
  )
})

function CatalogueFailure({
  error,
  retrying,
  onRetry,
}: {
  error: unknown
  retrying: boolean
  onRetry: () => void
}) {
  const { t } = useLingui()
  return (
    <Callout tone="danger" role="alert" icon={IconAlertTriangle} title={t`Catalogue unavailable`}>
      <Stack gap="sm" align="flex-start">
        <Text size="sm">{errorText(error)}</Text>
        <Button
          size="xs"
          variant="default"
          leftSection={<IconRefresh size={16} />}
          loading={retrying}
          onClick={onRetry}
        >
          <Trans>Try again</Trans>
        </Button>
      </Stack>
    </Callout>
  )
}

export const TrendingSection = memo(function TrendingSection({
  rail,
  loading,
  failure,
  retrying,
  onRetry,
  seriesIdFor,
  onOpen,
  onShowAll,
}: {
  rail: DiscoverRail | undefined
  loading: boolean
  /** Set only while the catalogue section, which says it otherwise, is off. */
  failure: unknown
  retrying: boolean
  onRetry: () => void
  seriesIdFor: SeriesIdFor
  onOpen: OpenItem
  onShowAll: (rail: DiscoverRail) => void
}) {
  return (
    <>
      {failure ? <CatalogueFailure error={failure} retrying={retrying} onRetry={onRetry} /> : null}
      {rail ? (
        <div>
          <SectionHeader
            icon={IconFlame}
            title={rail.title}
            action={
              <Group gap="sm" wrap="nowrap">
                <Text size="sm" c="var(--ink-3)" visibleFrom="sm">
                  <Trans>Places climbed this month</Trans>
                </Text>
                <ShowAll onClick={() => onShowAll(rail)} />
              </Group>
            }
            chevron
          />
          <DiscoverTrendingChart items={rail.items} seriesIdFor={seriesIdFor} onOpen={onOpen} />
        </div>
      ) : loading ? (
        <RailSkeleton title />
      ) : null}
    </>
  )
})

function CatalogueSkeleton({ density }: { density: Density }) {
  return (
    <div aria-hidden>
      <Group gap={24} wrap="wrap" mb="md" pb={10}>
        {[62, 84, 76, 68, 92].map((width) => (
          <Skeleton key={width} h={12} w={width} />
        ))}
      </Group>
      <Group justify="space-between" mb="sm">
        <Skeleton h={10} w={64} />
        <Skeleton h={24} w={88} radius="md" />
      </Group>
      <PosterSkeletons density={density} />
    </div>
  )
}

export const CatalogueSection = memo(function CatalogueSection({
  rails,
  loading,
  failure,
  retrying,
  onRetry,
  density,
  cols,
  seriesIdFor,
  onOpen,
  onShowAll,
}: {
  /** The catalogue feeds without Trending. */
  rails: DiscoverRail[]
  loading: boolean
  failure: unknown
  retrying: boolean
  onRetry: () => void
  density: Density
  cols: DensityPref['cols']
  seriesIdFor: SeriesIdFor
  onOpen: OpenItem
  onShowAll: (rail: DiscoverRail) => void
}) {
  const { t } = useLingui()
  return (
    <div>
      <SectionHeader icon={IconCompass} title={t`Browse the catalogue`} />
      {failure ? (
        <CatalogueFailure error={failure} retrying={retrying} onRetry={onRetry} />
      ) : loading ? (
        <CatalogueSkeleton density={density} />
      ) : rails.length > 0 ? (
        <DiscoverCatalogueWays cols={cols} seriesIdFor={seriesIdFor} onOpen={onOpen}>
          <DiscoverCatalogue
            rails={rails}
            cols={cols}
            seriesIdFor={seriesIdFor}
            onOpen={onOpen}
            onShowMore={onShowAll}
          />
        </DiscoverCatalogueWays>
      ) : (
        <EmptyState
          title={t`Nothing to browse yet`}
          description={t`The catalogue rails need the local MangaBaka database (Settings → Library → Metadata database).`}
        />
      )}
    </div>
  )
})

export const GenresSection = memo(function GenresSection({
  rails,
  loading,
  onOpen,
}: {
  rails: DiscoverRail[] | undefined
  loading: boolean
  onOpen: (rail: DiscoverRail) => void
}) {
  const { t } = useLingui()
  if (rails && rails.length > 0) {
    return (
      <div>
        <SectionHeader icon={IconLayoutGrid} title={t`Every genre`} count={rails.length} />
        <DiscoverGenreWall rails={rails} onOpen={onOpen} />
      </div>
    )
  }
  if (!loading) return null
  return (
    <div aria-hidden>
      <Skeleton h={18} w={130} mt="xl" mb="sm" />
      <DiscoverGenreWallSkeleton />
    </div>
  )
})
