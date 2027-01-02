import { useEffect, useMemo, useRef } from 'react'
import { useMediaQuery } from '@mantine/hooks'
import { useLingui } from '@lingui/react/macro'
import type { HeatmapDay } from '../../../api/hooks'
import { useReadingDays } from '../../../api/stats'
import { Panel } from '../../../components/ui/Panel'
import { SectionHeader } from '../../../components/ui/SectionHeader'
import { IconCalendar } from '../../../lib/icons'
import { scrollBehavior } from '../../../lib/scrollBehavior'
import { ReadingHeatmap } from '../ReadingHeatmap'
import { DayPanel } from './DayPanel'
import { DayRow } from './DayRow'
import { dayFigures, daysAround, readingDays } from './days'
import { DIARY_ID, useOpenDay } from './openDay'

const LAST_DAYS = 6

/**
 * The year grid, the last reading days, and the day that is open: beside them on a wide window, right
 * under the grid on a narrow one. The open day is in the address; without one, a wide window shows the
 * newest.
 */
export function Diary({
  days,
  biggestDay,
  userId,
  alone,
}: {
  days: HeatmapDay[]
  /** The reader's biggest day ever, by Habits' count. */
  biggestDay?: string | null
  userId?: number
  /** Nothing else stands in its section, so it needs no heading of its own. */
  alone?: boolean
}) {
  const { t } = useLingui()
  const beside = !useMediaQuery('(max-width: 61.9375em)', false, { getInitialValueInEffect: false })
  const [asked, openDay] = useOpenDay()

  const read = useMemo(() => readingDays(days), [days])
  const day = asked ?? (beside ? read.at(-1)?.date : undefined)
  const around = useMemo(() => (day === undefined ? {} : daysAround(read, day)), [read, day])
  // Habits counts first reads and the grid every read, so it is only said where both agree.
  const biggest = useMemo(() => {
    const best = biggestDay?.slice(0, 10)
    const count = read.find((d) => d.date === best)?.chapters
    return count !== undefined && read.every((d) => d.chapters <= count) ? best : undefined
  }, [read, biggestDay])

  const last = useMemo(() => read.slice(-LAST_DAYS).reverse(), [read])
  // list-state: the rows have their dates and figures already, this only adds covers
  const { data: lastDays, isPlaceholderData } = useReadingDays(last.at(-1)?.date ?? '', last[0]?.date ?? '', userId, last.length > 0)
  const detailOf = (date: string) => (isPlaceholderData ? undefined : lastDays?.find((d) => d.date === date))

  const panel = useRef<HTMLElement>(null)
  const opener = useRef<HTMLElement | null>(null)
  // What the panel still has to do for the last press. It may not be mounted yet when that comes.
  const wanted = useRef<{ focus: boolean; reveal: boolean } | null>(null)
  useEffect(() => {
    const el = panel.current
    if (!el || !wanted.current) return
    const { focus, reveal } = wanted.current
    wanted.current = null
    if (focus) el.focus({ preventScroll: true })
    if (reveal) el.scrollIntoView({ block: 'nearest', behavior: scrollBehavior() })
  })

  const press = (date: string, from: HTMLElement, keyboard: boolean) => {
    // Where nothing has to be open, the open day closes again.
    if (!beside && date === asked) {
      openDay(undefined)
      return
    }
    opener.current = from
    if (date === day) {
      if (keyboard) panel.current?.focus({ preventScroll: true })
      return
    }
    wanted.current = { focus: keyboard, reveal: !beside }
    openDay(date)
  }

  const leave = () => {
    const back = opener.current?.isConnected
      ? opener.current
      : document.querySelector<HTMLElement>(`#${DIARY_ID} .stats-heatmap-cell[data-date="${day}"]`)
    back?.focus()
  }

  const dayPanel = day !== undefined && (
    <DayPanel ref={panel} day={day} userId={userId} {...around} biggest={biggest} onOpen={openDay} onLeave={leave} />
  )

  return (
    <section id={DIARY_ID} className="diary" aria-label={t`Diary`}>
      {!alone && <SectionHeader icon={IconCalendar} title={t`Diary`} />}
      <div className="diary-grid" data-alone={day === undefined || undefined}>
        <Panel p="md">
          <ReadingHeatmap days={days} selected={day} onPress={press} />
          {!beside && dayPanel}
          {last.length > 0 && (
            <div className="day-rows diary-last" role="group" aria-label={t`Last reading days`}>
              {last.map((d) => {
                const detail = detailOf(d.date)
                return (
                  <DayRow
                    key={d.date}
                    date={d.date}
                    figures={dayFigures({ ...d, volumes: detail?.volumes })}
                    series={detail?.series}
                    seriesCount={detail?.seriesCount}
                    selected={d.date === day}
                    onPress={(e) => press(d.date, e.currentTarget, e.detail === 0)}
                  />
                )
              })}
            </div>
          )}
        </Panel>
        {beside && dayPanel && <Panel p="md">{dayPanel}</Panel>}
      </div>
    </section>
  )
}
