import '../../styles/stats'
import { useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { Box, Group, Text, VisuallyHidden } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import type { HeatmapDay } from '../../api/hooks'
import { formatDate, monthName } from '../../format'
import { isoDate } from './StatsRange'

const WEEKS = 53
const DAYS_IN_WEEK = 7

import { EMPTY_RING, HEAT_SHADES, heatLevel } from '../../lib/readingMetrics'
export { HEAT_SHADES, heatLevel }

/**
 * A GitHub-style year of reading. Columns are weeks, rows are weekdays starting Monday, with the
 * grid ending on the current week so today sits in the last column. With `onPress` the squares are
 * buttons: a click, Enter or Space hands over the day, its square and whether it came from the
 * keyboard. `selected` is the one marked. Both days are "yyyy-MM-dd".
 */
export function ReadingHeatmap({
  days,
  selected,
  onPress,
}: {
  days: HeatmapDay[]
  selected?: string
  onPress?: (date: string, square: HTMLElement, keyboard: boolean) => void
}) {
  const { i18n, t } = useLingui()
  const { columns, monthLabels, todayKey, daysSoFar, daysRead, chaptersRead } = useMemo(() => {
    const byDate = new Map(days.map((d) => [d.date.slice(0, 10), d]))

    const today = new Date()
    // Walk back to the Monday of the current week, then back 52 more weeks.
    const end = new Date(today)
    end.setDate(end.getDate() - ((end.getDay() + 6) % 7))
    const start = new Date(end)
    start.setDate(start.getDate() - (WEEKS - 1) * DAYS_IN_WEEK)

    const cols: { date: string; chapters: number; seconds: number }[][] = []
    const labels: { index: number; label: string }[] = []
    let lastMonth = -1
    const todayIso = isoDate(today)
    let past = 0
    let read = 0
    let chapters = 0

    for (let w = 0; w < WEEKS; w++) {
      const column: { date: string; chapters: number; seconds: number }[] = []
      for (let d = 0; d < DAYS_IN_WEEK; d++) {
        const cell = new Date(start)
        cell.setDate(start.getDate() + w * DAYS_IN_WEEK + d)
        const key = isoDate(cell)
        const found = byDate.get(key)
        column.push({ date: key, chapters: found?.chapters ?? 0, seconds: found?.seconds ?? 0 })
        if (key <= todayIso) {
          past++
          if (found && (found.chapters > 0 || found.seconds > 0)) read++
          chapters += found?.chapters ?? 0
        }

        if (d === 0 && cell.getMonth() !== lastMonth) {
          lastMonth = cell.getMonth()
          labels.push({ index: w, label: monthName(cell.getMonth() + 1, 'short') })
        }
      }

      cols.push(column)
    }

    return {
      columns: cols,
      // The year can start in the last days of a month, whose name then has no room before the next one.
      monthLabels: labels.filter((label, i) => !labels[i + 1] || labels[i + 1].index - label.index > 2),
      todayKey: todayIso,
      daysSoFar: past,
      daysRead: read,
      chaptersRead: chapters,
    }
    // monthName is locale-bound: without i18n.locale here, a language switch would leave the
    // previous language's month names cached until days changed too.
  }, [days, i18n.locale])

  // Narrower than a year, the grid opens on its newest weeks, where today is.
  const scrollRef = useRef<HTMLDivElement>(null)
  const gridRef = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const el = scrollRef.current
    if (el) el.scrollLeft = getComputedStyle(el).direction === 'rtl' ? -el.scrollWidth : el.scrollWidth
  }, [columns])
  // A day opened from elsewhere can lie outside the weeks in view.
  useLayoutEffect(() => {
    const el = scrollRef.current
    const square = selected && gridRef.current?.querySelector(`[data-date="${selected}"]`)
    if (!el || !square) return
    const box = el.getBoundingClientRect()
    const at = square.getBoundingClientRect()
    if (at.left < box.left || at.right > box.right) el.scrollLeft += at.left + at.width / 2 - box.left - box.width / 2
  }, [columns, selected])

  // Single-tab-stop roving focus: default to today (last active cell) and move with arrow keys.
  const [focusedDate, setFocusedDate] = useState<string>(selected ?? todayKey)
  const [lastSelected, setLastSelected] = useState(selected)
  if (selected !== lastSelected) {
    setLastSelected(selected)
    if (selected) setFocusedDate(selected)
  }
  // An address can name a day from before the first square, which leaves the grid without a tab stop.
  const activeDate = focusedDate >= columns[0][0].date && focusedDate <= todayKey ? focusedDate : todayKey

  const onCellKeyDown = (weekIdx: number, dayIdx: number, e: KeyboardEvent<HTMLElement>) => {
    if (onPress && (e.key === 'Enter' || e.key === ' ')) {
      e.preventDefault()
      onPress(columns[weekIdx][dayIdx].date, e.currentTarget, true)
      return
    }
    let nextW = weekIdx
    let nextD = dayIdx
    const week = getComputedStyle(e.currentTarget).direction === 'rtl' ? -1 : 1
    if (e.key === 'ArrowRight') nextW += week
    else if (e.key === 'ArrowLeft') nextW -= week
    else if (e.key === 'ArrowDown') nextD += 1
    else if (e.key === 'ArrowUp') nextD -= 1
    else if (e.key === 'Home') {
      nextW = 0
      nextD = 0
    } else if (e.key === 'End') {
      nextW = columns.length - 1
      nextD = DAYS_IN_WEEK - 1
    } else {
      return
    }
    e.preventDefault()
    if (nextD < 0) {
      nextW -= 1
      nextD = DAYS_IN_WEEK - 1
    } else if (nextD >= DAYS_IN_WEEK) {
      nextW += 1
      nextD = 0
    }
    nextW = Math.max(0, Math.min(columns.length - 1, nextW))
    nextD = Math.max(0, Math.min(DAYS_IN_WEEK - 1, nextD))
    let candidate = columns[nextW]?.[nextD]
    // Clamp past-today cells in the final week back to today.
    while (candidate && candidate.date > todayKey && nextD > 0) {
      nextD -= 1
      candidate = columns[nextW]?.[nextD]
    }
    if (!candidate || candidate.date > todayKey) return
    setFocusedDate(candidate.date)
    const target = gridRef.current?.querySelector<HTMLElement>(`[data-date="${candidate.date}"]`)
    target?.focus()
  }

  return (
    <div>
      {/* With nothing read the grid is all empty cells, so the summary is said aloud for everyone. */}
      {daysRead === 0 ? (
        <Text size="sm" c="var(--ink-3)">
          {plural(daysSoFar, { one: 'Nothing read in the last day.', other: 'Nothing read in the last # days.' })}
        </Text>
      ) : (
        <VisuallyHidden>
          {t`Read on ${daysRead} of the last ${daysSoFar} days.`}{' '}
          {plural(chaptersRead, { one: '# chapter in total.', other: '# chapters in total.' })}
        </VisuallyHidden>
      )}
      <Box ref={scrollRef} className="stats-heatmap-scroll" role="region" aria-label={t`Reading days`} tabIndex={0}>
        <div className="stats-heatmap-inner">
          <div className="stats-heatmap-months">
            {columns.map((_, i) => {
              const label = monthLabels.find((m) => m.index === i)
              return (
                <span key={i} className="stats-heatmap-month">
                  {label?.label ?? ''}
                </span>
              )
            })}
          </div>
          <div ref={gridRef} className="stats-heatmap-grid">
            {columns.map((column, i) => (
              <div key={i} className="stats-heatmap-col">
                {column.map((cell, dayIdx) => {
                  // Appending a local time-of-day avoids the bare "yyyy-MM-dd" being read as UTC
                  // midnight, which would shift the printed date back a day west of UTC.
                  const cellDate = formatDate(`${cell.date}T00:00:00`)
                  const chapters = cell.chapters
                  const nothingRead = chapters === 0 && cell.seconds === 0
                  const level = heatLevel(cell.chapters, cell.seconds)
                  // The last column runs to Sunday; days that have not happened are not missed days.
                  if (cell.date > todayKey) {
                    return (
                      <span
                        key={cell.date}
                        className="stats-heatmap-cell stats-heatmap-cell-future"
                        style={{ background: HEAT_SHADES[0] }}
                      />
                    )
                  }
                  const minutes = Math.max(1, Math.round(cell.seconds / 60))
                  const tip = nothingRead
                    ? t`${cellDate}: nothing read`
                    : chapters === 0
                      ? plural(minutes, { one: `${cellDate}: # minute`, other: `${cellDate}: # minutes` })
                      : plural(chapters, {
                          one: `${cellDate}: # chapter`,
                          other: `${cellDate}: # chapters`,
                        })
                  return (
                    <span
                      key={cell.date}
                      className="stats-heatmap-cell"
                      data-date={cell.date}
                      tabIndex={cell.date === activeDate ? 0 : -1}
                      aria-label={tip}
                      data-tip={tip}
                      data-empty={level === 0 || undefined}
                      data-selected={cell.date === selected || undefined}
                      role={onPress && 'button'}
                      aria-pressed={onPress && cell.date === selected}
                      onClick={onPress && ((e) => onPress(cell.date, e.currentTarget, false))}
                      onFocus={() => setFocusedDate(cell.date)}
                      onKeyDown={(e) => onCellKeyDown(i, dayIdx, e)}
                      style={{ background: HEAT_SHADES[level] }}
                    />
                  )
                })}
              </div>
            ))}
          </div>
        </div>
      </Box>
      <Group justify="flex-end" gap={4} mt="xs">
        <Text size="xs" c="var(--ink-3)">
          <Trans>Less</Trans>
        </Text>
        {HEAT_SHADES.map((shade) => (
          <Box
            key={shade}
            aria-hidden
            style={{
              width: 11,
              height: 11,
              borderRadius: 'var(--radius-2xs)',
              background: shade,
              boxShadow: shade === HEAT_SHADES[0] ? EMPTY_RING : undefined,
            }}
          />
        ))}
        <Text size="xs" c="var(--ink-3)">
          <Trans>More</Trans>
        </Text>
      </Group>
    </div>
  )
}
