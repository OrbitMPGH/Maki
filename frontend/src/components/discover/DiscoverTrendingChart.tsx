import { Button, VisuallyHidden } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import type { RecommendationItem } from '../../api/hooks'
import { useAuth } from '../../auth/AuthProvider'
import { sectionSource } from '../../api/shortlist'
import { IconArrowRight, IconArrowUp, IconPlus } from '../../lib/icons'
import { formatNumber } from '../../format'
import { cleanSynopsis } from '../../lib/synopsis'
import { ScoreInline } from '../ui/ScoreInline'
import { MetaList } from '../ui/MetaList'
import type { OpenItem } from '../ui/DiscoverRail'
import { ShortlistButton } from './ShortlistButton'
import { heroCoverUrl, recommendationCoverProps } from '../../lib/coverSrcSet'
import { thumbHashStyle } from '../../lib/thumbhash'
import { fadeInImage } from '../../lib/useImageReveal'
import { FadeCover } from './FadeCover'
import { StatusMark } from './StatusMark'

/** The most ranks on the page, on the widest chart: number one plus five columns of three. CSS hides
 *  the columns a narrower chart has no room for, down to three (the top ten). */
const SHOWN = 16

/**
 * Trending as a chart rather than another poster rail. Number one is the chart's first and largest
 * entry, with its cover and synopsis; the next ranks follow in columns of three read top to bottom. Every
 * entry carries how far it climbed this month, which is what puts it on the chart.
 */
export function DiscoverTrendingChart({
  items,
  seriesIdFor,
  onOpen,
}: {
  items: RecommendationItem[]
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpen: OpenItem
}) {
  const { t } = useLingui()
  const { can } = useAuth()
  const [first, ...rest] = items.slice(0, SHOWN)
  if (!first) return null
  const source = sectionSource('trending')
  const cover = heroCoverUrl(first)
  const owned = seriesIdFor(first) != null
  const synopsis = cleanSynopsis(first.description)

  return (
    <div className="discover-chart">
      <div className="discover-chart-first">
        <span className="discover-chart-rank">
          <span aria-hidden>1</span>
          <VisuallyHidden>{t`Number 1`}</VisuallyHidden>
        </span>
        <button
          type="button"
          className="discover-chart-poster"
          onClick={() => onOpen(first, source)}
          aria-label={t`View ${first.title}`}
          style={cover ? thumbHashStyle(first.thumbHash) : undefined}
        >
          {cover ? (
            <img {...fadeInImage} src={cover} alt="" loading="lazy" decoding="async" />
          ) : (
            <span className="discover-chart-blank" />
          )}
        </button>
        <div className="discover-chart-first-copy">
          <button type="button" className="discover-chart-first-title" onClick={() => onOpen(first, source)}>
            {first.title}
          </button>
          <ChartFacts item={first} />
          <Climb value={first.climb} long />
          {synopsis && <p className="discover-chart-synopsis">{synopsis}</p>}
          <div className="discover-chart-actions">
            {owned ? (
              <Button size="sm" variant="light" rightSection={<IconArrowRight size={16} />} onClick={() => onOpen(first, source)}>
                <Trans>View in library</Trans>
              </Button>
            ) : (
              <>
                <Button size="sm" leftSection={<IconPlus size={16} />} onClick={() => onOpen(first, source)}>
                  {can('AddSeries') ? <Trans>View and add</Trans> : <Trans>Request</Trans>}
                </Button>
                <ShortlistButton providerId={first.providerId} title={first.title} cover={first.thumbUrl ?? first.coverUrl} source={source} compact />
              </>
            )}
          </div>
        </div>
      </div>
      <ol className="discover-chart-rest" start={2}>
        {rest.map((item, i) => {
          const coverProps = recommendationCoverProps(item)
          return (
            <li key={item.providerId}>
              <button type="button" className="discover-chart-row" onClick={() => onOpen(item, source)}>
                <span className="discover-chart-row-rank" aria-hidden>
                  {i + 2}
                </span>
                {coverProps ? (
                  <FadeCover
                    {...coverProps}
                    sizes="48px"
                    thumbHash={item.thumbHash}
                    className="discover-chart-row-cover"
                    loading="lazy"
                    decoding="async"
                  />
                ) : (
                  <span className="discover-chart-blank" />
                )}
                <span className="discover-chart-row-copy">
                  <span className="discover-chart-row-title">{item.title}</span>
                  <ChartFacts item={item} />
                  <Climb value={item.climb} />
                </span>
              </button>
            </li>
          )
        })}
      </ol>
    </div>
  )
}

function ChartFacts({ item }: { item: RecommendationItem }) {
  return (
    <MetaList
      inline
      className="discover-chart-facts"
      items={[
        <StatusMark key="status" status={item.status} word={false} />,
        item.totalChapters != null ? <Trans key="ch">{item.totalChapters} ch.</Trans> : null,
        item.rating != null ? <ScoreInline key="score" score={item.rating} /> : null,
      ]}
    />
  )
}

/** The month's climb. The section header says what the number counts, so a row shows only the figure. */
function Climb({ value, long }: { value?: number | null; long?: boolean }) {
  if (value == null) return null
  const places = formatNumber(value)
  return (
    <span className="discover-chart-climb">
      <IconArrowUp size={12} />
      {long ? <Plural value={value} one="# place this month" other="# places this month" /> : places}
    </span>
  )
}
