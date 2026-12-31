import { useRef, type CSSProperties } from 'react'
import { Group, SegmentedControl } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { plural } from '@lingui/core/macro'
import type { ActivityStats } from '../../../api/hooks'
import { Panel } from '../../../components/ui/Panel'
import { PanelTitle } from '../../../components/ui/PanelTitle'
import { Reflow } from '../../../components/ui/Reflow'
import { SectionHeader } from '../../../components/ui/SectionHeader'
import { formatTimeSpent } from '../../../format'
import { IconBooks, IconHourglassLow, IconTrophy } from '../../../lib/icons'
import { usePageState } from '../../../lib/pageState'
import { StatsCover } from '../StatsCover'
import { shelfShape } from './shelfShape'

type Order = 'time' | 'chapters'

const MOST = 9
const BARELY = 4

/** What was read in the window as covers, the first one largest, and the series barely touched beside it. */
export function WhatYouRead({ activity }: { activity: Pick<ActivityStats, 'topRead' | 'topByTime' | 'leastRead'> }) {
  const { t } = useLingui()
  const shelfRef = useRef<HTMLUListElement>(null)
  const [picked, setPicked] = usePageState<Order | null>('stats:most-read', null)
  const { topRead, topByTime } = activity
  // Only the built-in reader records time, so the fuller list goes first.
  const order: Order =
    topByTime.length === 0
      ? 'chapters'
      : topRead.length === 0
        ? 'time'
        : (picked ?? (topByTime.length < Math.min(MOST, topRead.length) ? 'chapters' : 'time'))
  const most = (order === 'time' ? topByTime : topRead).slice(0, MOST)
  const barely = activity.leastRead.slice(0, BARELY)
  if (most.length === 0 && barely.length === 0) return null

  const chapterCount = (count: number) => plural(count, { one: '# ch.', other: '# ch.' })
  const linkTo = (seriesId: number | null) => (seriesId === null ? {} : { to: `/series/${seriesId}` })
  const shape = shelfShape(most.length)
  return (
    <div>
      <SectionHeader icon={IconTrophy} title={t`What you read`} />
      <div className="what-read" data-both={(most.length > 0 && barely.length > 0) || undefined}>
        {most.length > 0 && (
          <Panel p="md">
            <Group justify="space-between" align="flex-start" className="panel-title-row">
              <PanelTitle icon={IconBooks}>{t`Most read`}</PanelTitle>
              {topRead.length > 0 && topByTime.length > 0 && Math.max(topRead.length, topByTime.length) > 1 && (
                <SegmentedControl
                  aria-label={t`Most read`}
                  size="xs"
                  value={order}
                  onChange={(v) => setPicked(v as Order)}
                  data={[
                    { value: 'time', label: t`By time` },
                    { value: 'chapters', label: t`By chapters` },
                  ]}
                />
              )}
            </Group>
            <ul
              ref={shelfRef}
              className="what-read-most"
              data-few={most.length < 7 || undefined}
              data-fill={shape.cells.some((cell) => !cell.big) || undefined}
              style={{ '--columns': shape.columns } as CSSProperties}
            >
              <Reflow within={shelfRef} kind="card" order={order}>
                {most.map((s, i) => {
                  const chapters = s.count > 0 ? chapterCount(s.count) : null
                  const time = s.seconds > 0 ? formatTimeSpent(s.seconds) : null
                  const { big, phone } = shape.cells[i]
                  return (
                    <li
                      key={s.seriesId ?? s.title}
                      data-reflow={`read:${s.seriesId ?? s.title}`}
                      data-big={big || undefined}
                      data-phone={phone}
                    >
                      <StatsCover
                        seriesId={s.seriesId}
                        title={s.title}
                        coverUrl={s.coverUrl}
                        rank={i + 1}
                        small={chapters ?? time}
                        end={chapters && time}
                        sizes={big ? '400px' : '190px'}
                        {...linkTo(s.seriesId)}
                      />
                    </li>
                  )
                })}
              </Reflow>
            </ul>
          </Panel>
        )}
        {barely.length > 0 && (
          <Panel p="md">
            <PanelTitle icon={IconHourglassLow}>{t`Barely touched`}</PanelTitle>
            <ul className="what-read-barely">
              {barely.map((s) => (
                <li key={s.seriesId ?? s.title}>
                  <StatsCover
                    seriesId={s.seriesId}
                    title={s.title}
                    coverUrl={s.coverUrl}
                    small={chapterCount(s.count)}
                    {...linkTo(s.seriesId)}
                  />
                  {/* In place of the title on a cover too small to hold it, which a screen reader still hears. */}
                  <span className="what-read-name" aria-hidden>
                    {s.seriesId === null ? (
                      s.title
                    ) : (
                      <Link to={`/series/${s.seriesId}`} tabIndex={-1}>
                        {s.title}
                      </Link>
                    )}
                  </span>
                </li>
              ))}
            </ul>
          </Panel>
        )}
      </div>
    </div>
  )
}
