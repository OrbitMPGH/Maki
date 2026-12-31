import { memo, useState } from 'react'
import { Button, Group, SimpleGrid, Text } from '@mantine/core'
import { IconChevronRight } from '../../lib/icons'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import type { DiscoverRail, RecommendationItem } from '../../api/hooks'
import { onRovingKeyDown } from '../../lib/rovingFocus'
import { RecommendationCard, type OpenItem } from '../ui/DiscoverRail'
import { sectionSource } from '../../api/shortlist'
import { CATALOGUE_PAGE, useWholeRows } from '../../lib/wholeRows'
import { EmptyState } from '../ui/EmptyState'

/**
 * The catalogue rails as one grid with a chip row, instead of five stacked rails.
 *
 * <p>
 * Popular, Top rated, Newly released, Manhwa and Manhua are five answers to the same question, and
 * as five rails they cost five screens of scrolling to compare. One grid shows more of the chosen
 * one than a rail ever did, and switching is instant because every rail is already in hand: this
 * component adds no request of its own.
 * </p>
 */
export const DiscoverCatalogue = memo(function DiscoverCatalogue({
  rails,
  cols,
  seriesIdFor,
  onOpen,
  onShowMore,
}: {
  /** The catalogue rails, in the order their chips should appear. */
  rails: DiscoverRail[]
  /** Columns per breakpoint, from the page's density. Poster size is the reader's call, not the
      window's, so this grid has no column count of its own. */
  cols: Record<string, number>
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpen: OpenItem
  /** Shows the selected feed in full, sorted and filtered, on the Add page. */
  onShowMore: (rail: DiscoverRail) => void
}) {
  const { t } = useLingui()
  const [activeKey, setActiveKey] = useState<string | null>(null)
  const active = rails.find((r) => r.key === activeKey) ?? rails[0]
  const shown = useWholeRows(active?.items ?? [], cols, CATALOGUE_PAGE)
  if (!active) return null

  return (
    <>
      <div className="series-tabs sub-tabs" role="tablist" aria-label={t`Catalogue feeds`} onKeyDown={onRovingKeyDown}>
        {rails.map((rail) => (
          <button
            key={rail.key}
            type="button"
            role="tab"
            aria-selected={rail.key === active.key}
            tabIndex={rail.key === active.key ? 0 : -1}
            data-active={rail.key === active.key || undefined}
            className="series-tab"
            onClick={() => setActiveKey(rail.key)}
          >
            {rail.title}
          </button>
        ))}
      </div>

      {active.items.length === 0 ? (
        <EmptyState compact framed mood="asleep" title={t`Nothing in this feed right now`} />
      ) : (
        <>
      <Group justify="space-between" mt="md" mb="sm">
        <Text c="var(--ink-3)" size="sm">
          <Plural value={shown.length} one="# title" other="# titles" />
        </Text>
        <Button
          variant="subtle"
          size="xs"
          rightSection={<IconChevronRight size={16} />}
          onClick={() => onShowMore(active)}
        >
          <Trans>Show all</Trans>
        </Button>
      </Group>

      <SimpleGrid cols={cols} spacing="md" className="discover-cat-grid">
        {shown.map((item) => (
          <RecommendationCard
            key={item.providerId}
            item={item}
            inLibrarySeriesId={seriesIdFor(item)}
            onOpen={onOpen}
            reasonOverride={null}
            savedFrom={sectionSource('catalogue')}
          />
        ))}
      </SimpleGrid>

      {(active.items.length >= CATALOGUE_PAGE || active.items.length > shown.length) && (
        <Group justify="center" mt="lg">
          <Button variant="default" rightSection={<IconChevronRight size={16} />} onClick={() => onShowMore(active)}>
            <Trans>Show all</Trans>
          </Button>
        </Group>
      )}
        </>
      )}
    </>
  )
})
