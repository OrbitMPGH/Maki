import { useLingui } from '@lingui/react/macro'
import { useReadingDays } from '../../api/stats'
import { DayRow } from '../../pages/stats/diary/DayRow'
import { dayFigures } from '../../pages/stats/diary/days'
import { showOwnStats } from '../../lib/pageState'
import { dayHref } from '../../pages/stats/diary/openDay'
import { Sheet } from '../ui/Sheet'
import type { WeekCell } from './ReadingWeeks'

/** Home's week on a phone: seven days, Monday first, each with what was read. A day opens in Stats. */
export default function ThisWeek({
  opened,
  cells,
  onClose,
  onExited,
}: {
  opened: boolean
  cells: WeekCell[]
  onClose: () => void
  onExited: () => void
}) {
  const { t } = useLingui()
  // list-state: the rows have their dates and figures already, this only adds covers
  const { data: days } = useReadingDays(cells[0].date, cells[cells.length - 1].date)
  return (
    <Sheet opened={opened} onClose={onClose} onExited={onExited} title={t`This week`}>
      <div className="day-rows">
        {cells.map((cell) => {
          const read = cell.chapters > 0 || cell.seconds > 0
          const detail = read ? days?.find((d) => d.date === cell.date) : undefined
          return (
            <DayRow
              key={cell.date}
              date={cell.date}
              figures={read ? dayFigures({ ...cell, volumes: detail?.volumes }) : cell.future ? '' : t`Nothing read`}
              series={detail?.series}
              seriesCount={detail?.seriesCount}
              quiet={!read}
              to={read ? dayHref(cell.date) : undefined}
              onPress={read ? showOwnStats : undefined}
            />
          )
        })}
      </div>
    </Sheet>
  )
}
