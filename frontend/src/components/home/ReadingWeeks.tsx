import '../../styles/day-row.css'
import { Fragment, Suspense, useEffect, useId, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { Popover, Skeleton } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { Link } from 'react-router-dom'
import { IconChevronRight, IconCircleCheck, IconFlame } from '../../lib/icons'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import type { HeatmapDay, ProgressSummary, ReadingGoal } from '../../api/hooks'
import { formatDate, formatNumber, formatTimeSpent, monthName, weekdayName } from '../../format'
import { useLabel } from '../../i18n-context'
import { GOAL_LABELS, HEAT_SHADES, heatLevel, metricProgress } from '../../lib/readingMetrics'
import { DUR, EASE_CSS, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { showOwnStats } from '../../lib/pageState'
import { pressable } from '../../lib/pressable'
import { retryableLazy } from '../../lib/retryableLazy'
import { LazyBoundary, LazyOverlay } from '../LazyOverlay'
import { ProgressBar } from '../ui/ProgressBar'
import { progressLength } from '../ui/progressLength'
import { fillFrom, ReturnText, useReturnMove } from './returnMove'

const WeeksDay = retryableLazy(() => import('./WeeksDay'))
const ThisWeek = retryableLazy(() => import('./ThisWeek'))

const WEEKS = 5

export interface WeekCell {
  date: string
  chapters: number
  seconds: number
  future: boolean
  today: boolean
  /** 1-based month number on the 1st, so the grid shows where a month starts. */
  monthStart: number | null
}

const dayKey = (d: Date) =>
  `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`

/**
 * The last five Monday-first weeks, ending with this one, so today always sits in the bottom row and
 * the grid is never empty on the 1st of a month. Totals cover the days up to today.
 */
export function rollingWeeks(days: HeatmapDay[], today = new Date()) {
  const byDate = new Map(days.map((d) => [d.date.slice(0, 10), d]))
  const todayKey = dayKey(today)
  const start = new Date(today.getFullYear(), today.getMonth(), today.getDate() - ((today.getDay() + 6) % 7) - (WEEKS - 1) * 7)

  const cells: WeekCell[] = []
  for (let i = 0; i < WEEKS * 7; i++) {
    const d = new Date(start.getFullYear(), start.getMonth(), start.getDate() + i)
    const key = dayKey(d)
    const found = byDate.get(key)
    cells.push({
      date: key,
      chapters: found?.chapters ?? 0,
      seconds: found?.seconds ?? 0,
      future: key > todayKey,
      today: key === todayKey,
      monthStart: d.getDate() === 1 ? d.getMonth() + 1 : null,
    })
  }

  const rows = Array.from({ length: WEEKS }, (_, r) => {
    const days = cells.slice(r * 7, r * 7 + 7)
    const first = days.find((c) => c.monthStart !== null)
    // The row a month starts in names it; the top row names the month it opens in otherwise.
    const month = first?.monthStart ?? (r === 0 ? Number(days[0].date.slice(5, 7)) : null)
    return { days, month }
  })

  const past = cells.filter((c) => !c.future)
  const read = (c: WeekCell) => c.chapters > 0 || c.seconds > 0
  return {
    cells,
    rows,
    // This week alone, for the phone form, which draws only the grid's last row.
    weekChapters: cells.slice(-7).reduce((sum, c) => sum + c.chapters, 0),
    chapters: past.reduce((sum, c) => sum + c.chapters, 0),
    seconds: past.reduce((sum, c) => sum + c.seconds, 0),
    daysRead: past.filter(read).length,
    daysSoFar: past.length,
    readToday: past.some((c) => c.today && read(c)),
  }
}

/** Time read for the narrow figure column: whole hours from ten up, where "32h 57m" ran past the card's edge. */
export function glanceTime(seconds: number): string {
  return formatTimeSpent(seconds < 10 * 3600 ? seconds : Math.round(seconds / 3600) * 3600)
}

const STATS_RHYTHM = '/stats?section=rhythm'

/** A goal that fits a five-week window: this week's, else today's. Month and year goals live on Stats. */
function shortGoal(goals: ReadingGoal[]): ReadingGoal | undefined {
  return goals.find((g) => g.period === 'Week') ?? goals.find((g) => g.period === 'Day')
}

/**
 * Home's glance: the last five weeks as a day grid in the Stats heatmap's shades, the streak, and the
 * window's totals. Hosted in the Continue hero it is a card in the hero's right column on wide
 * screens and a row under the actions otherwise; elsewhere it stands at its own slot. Its inner
 * layout follows its own width (`.reading-weeks` in theme.css). On a phone it keeps only this week's
 * row and this week's count, so it does not push the rest of Home a screen down.
 *
 * A square opens its day beside the card, and the phone's row opens the week. Both load on the press.
 */
export function ReadingWeeks({
  days,
  summary,
  hosted,
  loading,
  lead,
}: {
  days: HeatmapDay[]
  summary: ProgressSummary
  hosted?: boolean
  /** The series in the hero. Coming back from a chapter of it, the goal fills and today takes its colour. */
  lead?: number
  /** Same markup with the content hidden, held in the slot while the real data loads so the hero does not grow when it lands. */
  loading?: boolean
}) {
  const { t, i18n } = useLingui()
  const renderLabel = useLabel()
  const headingId = useId()
  const today = dayKey(new Date())
  // Keyed on the day so a page left open overnight rolls its window over on the next render.
  const weeks = useMemo(() => rollingWeeks(days, new Date(`${today}T00:00:00`)), [days, today])
  const { daysRead, daysSoFar, weekChapters } = weeks
  const weekdays = useMemo(() => Array.from({ length: 7 }, (_, i) => weekdayName(i, 'narrow')), [i18n.locale])

  const { currentStreak, longestStreak, showStreaks } = summary
  const goal = shortGoal(summary.goals)
  const streakLine =
    currentStreak === 0
      ? t`Read a chapter to start a streak`
      : weeks.readToday
        ? plural(longestStreak, {
            one: 'Longest streak: # day',
            other: 'Longest streak: # days',
          })
        : t`Read today to keep it going`
  const cardRef = useRef<HTMLDivElement>(null)
  const goalPart = goal ? progressLength(goal.progress, goal.target) : 0
  useReturnMove(lead, goalPart, (from) =>
    fillFrom(cardRef.current?.querySelector('.reading-weeks-bar'), from, goalPart, DUR.fast),
  )
  const todayCell = weeks.cells.find((c) => c.today)
  const todayLevel = todayCell ? heatLevel(todayCell.chapters, todayCell.seconds) : 0
  useReturnMove(lead, todayLevel, (from) => {
    const cell = cardRef.current?.querySelector('[data-today]')
    if (!cell || todayLevel < from) return
    const delay = pacedMs(DUR.fast)
    const shade = (level: number) => (level > 0 ? HEAT_SHADES[level] : 'var(--surface-hover)')
    cell.animate(
      { backgroundColor: [shade(from), shade(todayLevel)] },
      { duration: pacedMs(DUR.medium), delay, easing: EASE_MOVE_CSS, fill: 'backwards' },
    )
    cell.animate({ scale: [1, 1.22, 1], offset: [0, 0.35, 1] }, { duration: pacedMs(DUR.slide), delay, easing: EASE_CSS })
  })

  // The phone form shows ten-pixel squares, so there the row is one button.
  const slim = useMediaQuery('(max-width: 36em)', false, { getInitialValueInEffect: false })
  const [day, setDay] = useState<string | null>(null)
  const [opened, setOpened] = useState(false)
  const [weekOpen, setWeekOpen] = useState(false)
  const dropdownRef = useRef<HTMLDivElement>(null)
  const [stop, setStop] = useState(today)
  const stopDate = weeks.cells.some((c) => c.date === stop && !c.future) ? stop : today
  const openCell = weeks.cells.find((c) => c.date === day)
  // Home stays in memory behind other pages, and a panel left open would stand over them.
  useEffect(
    () => () => {
      setOpened(false)
      setWeekOpen(false)
    },
    [],
  )
  const focusCell = (date: string | null) =>
    cardRef.current?.querySelector<HTMLElement>(`[data-date="${date}"]`)?.focus({ preventScroll: true })
  const closeDay = () => {
    setOpened(false)
    if (dropdownRef.current?.contains(document.activeElement)) focusCell(day)
  }
  const pressCell = (date: string) => {
    if (opened && date === day) {
      closeDay()
      return
    }
    setDay(date)
    setOpened(true)
  }
  const onCellKeyDown = (index: number, e: KeyboardEvent<HTMLElement>) => {
    const forward = getComputedStyle(e.currentTarget).direction === 'rtl' ? -1 : 1
    const steps: Record<string, number> = { ArrowRight: forward, ArrowLeft: -forward, ArrowDown: 7, ArrowUp: -7 }
    const last = weeks.daysSoFar - 1
    const to = e.key === 'Home' ? 0 : e.key === 'End' ? last : e.key in steps ? index + steps[e.key] : undefined
    if (to === undefined) return
    e.preventDefault()
    const next = weeks.cells[Math.min(to, last)]
    if (!next) return
    setStop(next.date)
    focusCell(next.date)
  }
  const weekRead = weeks.cells.slice(-7).filter((c) => c.chapters > 0 || c.seconds > 0).length
  const gridProps = loading
    ? {}
    : slim
      ? {
          ...pressable(() => setWeekOpen(true)),
          'aria-haspopup': 'dialog' as const,
          'aria-label': plural(weekRead, { one: 'This week: read on # day', other: 'This week: read on # days' }),
        }
      : { role: 'group', 'aria-label': t`Read on ${daysRead} of the last ${daysSoFar} days` }

  const currentStreakLabel = plural(currentStreak, { one: 'Current streak: # day', other: 'Current streak: # days' })

  return (
    <section
      className="home-glance reading-weeks"
      data-hosted={hosted || undefined}
      data-loading={loading || undefined}
      aria-hidden={loading || undefined}
      aria-labelledby={loading ? undefined : headingId}
    >
      <Popover
        opened={opened && !slim && openCell !== undefined}
        onChange={(open) => !open && closeDay()}
        // Beside the card, so the other squares stay in reach.
        position="left-start"
        middlewares={{ flip: { fallbackPlacements: ['right-start', 'bottom', 'top'] }, shift: { padding: 12 } }}
        width={340}
        trapFocus
        withRoles={false}
      >
        <Popover.Target>
          <div ref={cardRef} className="reading-weeks-card">
            <div className="reading-weeks-head">
              <div className="reading-weeks-heading">
                <h2 id={headingId} className="reading-weeks-title">
                  {/* One of the two is hidden by width; a hidden one drops out of the section's name too.
                      The phone heading is read but not seen, so it holds no link: the count line links instead. */}
                  <Link to={STATS_RHYTHM} onClick={showOwnStats} className="reading-weeks-title-weeks">
                    <Trans>Last 5 weeks</Trans>
                    <IconChevronRight size={12} aria-hidden />
                  </Link>
                  <span className="reading-weeks-title-week">
                    <Trans>This week</Trans>
                  </span>
                </h2>
                {showStreaks && <span className="reading-weeks-sub">{streakLine}</span>}
              </div>
              {showStreaks && (
                <span
                  role="img"
                  className="reading-weeks-streak"
                  data-lit={weeks.readToday || undefined}
                  aria-label={currentStreakLabel}
                >
                  <IconFlame size={16} aria-hidden />
                  <span aria-hidden>
                    <Plural value={currentStreak} one="#-day streak" other="#-day streak" />
                  </span>
                </span>
              )}
            </div>

            <div
              className="reading-weeks-grid"
              {...gridProps}
            >
              <span className="reading-weeks-month" aria-hidden />
              {weekdays.map((letter, i) => (
                <span key={`d${i}`} className="reading-weeks-weekday" aria-hidden>
                  {letter}
                </span>
              ))}
              {weeks.rows.map((row, r) => (
                <Fragment key={row.days[0].date}>
                  <span className="reading-weeks-month" aria-hidden>
                    {row.month !== null && monthName(row.month, 'short')}
                  </span>
                  {row.days.map((cell, d) => {
                    // Level 0 is the Stats panel's ground, which is this card's too, so an empty day keeps its own fill.
                    const level = cell.future ? 0 : heatLevel(cell.chapters, cell.seconds)
                    const shade = level > 0 ? HEAT_SHADES[level] : undefined
                    // Today and the 1st carry their day number, the 1st as the anchor for the month beside its row.
                    const mark = cell.today || cell.monthStart !== null ? String(Number(cell.date.slice(8))) : null
                    const monthMark = (!cell.today && cell.monthStart !== null) || undefined
                    if (cell.future) {
                      return (
                        <span key={cell.date} className="reading-weeks-day" data-future data-month={monthMark}>
                          {mark}
                        </span>
                      )
                    }
                    const cellDate = formatDate(`${cell.date}T00:00:00`)
                    const chapters = cell.chapters
                    const label =
                      chapters === 0 && cell.seconds === 0
                        ? t`${cellDate}: nothing read`
                        : plural(chapters, { one: `${cellDate}: # chapter`, other: `${cellDate}: # chapters` })
                    const pressed = opened && cell.date === day
                    // The shared tip layer rather than a Mantine Tooltip per day: the glance renders twice
                    // (one copy hidden), so that was seventy floating instances on Home.
                    return (
                      <span
                        key={cell.date}
                        {...(slim || loading
                          ? { 'aria-hidden': true }
                          : {
                              ...pressable(() => pressCell(cell.date)),
                              tabIndex: cell.date === stopDate ? 0 : -1,
                              'aria-label': label,
                              'aria-haspopup': 'dialog' as const,
                              'aria-expanded': pressed,
                              'data-tip': label,
                              onFocus: () => setStop(cell.date),
                            })}
                        onKeyDownCapture={slim || loading ? undefined : (e) => onCellKeyDown(r * 7 + d, e)}
                        className="reading-weeks-day"
                        data-date={cell.date}
                        data-open={pressed || undefined}
                        data-today={cell.today || undefined}
                        data-month={monthMark}
                        data-empty={level === 0 || undefined}
                        style={shade ? { background: shade } : undefined}
                      >
                        {mark}
                      </span>
                    )
                  })}
                </Fragment>
              ))}
            </div>

            <div className="reading-weeks-figures">
              <div className="reading-weeks-fig">
                <span className="reading-weeks-n figure">{formatNumber(weeks.chapters)}</span>
                <span className="reading-weeks-l">
                  <Trans>Chapters</Trans>
                </span>
              </div>
              <div className="reading-weeks-fig">
                <span className="reading-weeks-n figure">{glanceTime(weeks.seconds)}</span>
                <span className="reading-weeks-l">
                  <Trans>Time read</Trans>
                </span>
              </div>
              <div className="reading-weeks-fig">
                <span className="reading-weeks-n figure">
                  {formatNumber(daysRead)}
                  <small>/{formatNumber(daysSoFar)}</small>
                </span>
                <span className="reading-weeks-l">
                  <Trans>Days read</Trans>
                </span>
              </div>
            </div>

            {!goal && (
              <Link to={STATS_RHYTHM} onClick={showOwnStats} className="reading-weeks-week">
                {plural(weekChapters, { one: '# chapter this week', other: '# chapters this week' })}
                <IconChevronRight size={12} />
              </Link>
            )}

            {goal && (
              <div className="reading-weeks-goal">
                <Link to={STATS_RHYTHM} onClick={showOwnStats} className="reading-weeks-goal-t">
                  {renderLabel(GOAL_LABELS[goal.period])}: <b><ReturnText seriesId={lead} text={formatNumber(goal.progress)} /></b> / {metricProgress(goal.metric, goal.target)}
                  {goal.progress >= goal.target && <IconCircleCheck size={13} className="reading-weeks-done" aria-hidden />}
                  <IconChevronRight size={12} className="reading-weeks-go" />
                </Link>
                <ProgressBar kind="read" value={goal.progress} max={goal.target} className="reading-weeks-bar" />
              </div>
            )}
          </div>
        </Popover.Target>
        <Popover.Dropdown ref={dropdownRef} className="weeks-day" role="dialog" aria-label={t`Reading day`}>
          {openCell && (
            <LazyBoundary onError={WeeksDay.reset}>
              <Suspense fallback={<Skeleton h={160} />}>
                <WeeksDay cell={openCell} onLeave={() => setOpened(false)} />
              </Suspense>
            </LazyBoundary>
          )}
        </Popover.Dropdown>
      </Popover>
      <LazyOverlay
        open={weekOpen}
        onFailed={() => {
          ThisWeek.reset()
          setWeekOpen(false)
        }}
      >
        {(committed, onExited) => (
          <ThisWeek opened={weekOpen && committed} cells={weeks.cells.slice(-7)} onClose={() => setWeekOpen(false)} onExited={onExited} />
        )}
      </LazyOverlay>
    </section>
  )
}

const PLACEHOLDER_SUMMARY: ProgressSummary = {
  enabled: true,
  showStreaks: true,
  level: { level: 1, xp: 0, intoLevel: 0, levelSpan: 1, nextLevelXp: 1, progress: 0 },
  chaptersRead: 0,
  readingSeconds: 0,
  seriesFinished: 0,
  daysRead: 0,
  currentStreak: 0,
  longestStreak: 0,
  earned: 0,
  total: 0,
  recent: [],
  goals: [],
}

/** Holds the glance's slot at its height while the summary and heatmap load. */
export function ReadingWeeksPlaceholder({ hosted }: { hosted?: boolean }) {
  return <ReadingWeeks days={[]} summary={PLACEHOLDER_SUMMARY} hosted={hosted} loading />
}
