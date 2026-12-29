import type { ReleaseDayDto, ReleaseOutlookDto } from '../../api/releases'
import { formatRecentDate, monthName, windowDay } from '../../format'

const DAY = 86_400_000
/**
 * The widths the labels are laid out for: the narrowest the line is ever drawn, and a wide panel (the
 * container query of `.release-line` picks one). What fits here fits at every width above: only the gaps grow.
 */
export const NARROWEST = 280
export const WIDE = 600
const LABEL_GAP = 10
/** Nothing on the line is shorter than this, so one release today is not the whole width. */
const SHORTEST_DAYS = 14
const KEEP_DAYS = 8
const KEEP_EXPECTED = 6

export type TimelineLabelKind = 'today' | 'span' | 'announced' | 'last' | 'month'

export interface TimelineLabel {
  kind: TimelineLabelKind
  text: string
  /** Where on the line it stands, 0 to 1. */
  at: number
  /** Which part of the text stands at that place. */
  align: 'start' | 'center' | 'end'
}

export interface Timeline {
  dots: { at: number; release: ReleaseDayDto }[]
  today: number
  span: { at: number; width: number } | null
  announced: number | null
  /** The first of each month (or year) that has a name under the line. */
  marks: number[]
  labels: TimelineLabel[]
}

/** About what the text takes at 13px. Han, kana and hangul are a full square. */
const widthOf = (text: string) =>
  [...text].reduce((sum, char) => sum + (/[\u1100-\u11ff\u3040-\u30ff\u3400-\u9fff\uac00-\ud7af]/.test(char) ? 13 : 7), 0)

/**
 * Old days go while the first gap alone would take a fifth of the line, or one release years ago squeezes
 * the rest together. With something `expected` they also go until the stretch it is in has a quarter of the line.
 */
function daysWithRoom(releases: ReleaseDayDto[], end: number, expected: boolean): ReleaseDayDto[] {
  const day = (i: number) => windowDay(releases[i].at).getTime()
  const ahead = end - day(releases.length - 1)
  let from = 0
  while (releases.length - from > (expected ? KEEP_EXPECTED : KEEP_DAYS)) {
    const loneFirst = day(from + 1) - day(from) > (end - day(from)) * 0.2
    if (!loneFirst && !(expected && ahead < (end - day(from)) * 0.25)) break
    from++
  }
  return releases.slice(from)
}

/** The first days of every `step`th month after `from`, up to `to`. */
function monthStarts(from: number, to: number, step: number): Date[] {
  const starts: Date[] = []
  const first = new Date(from)
  for (let i = 1; ; i++) {
    const start = new Date(first.getFullYear(), first.getMonth() + i, 1)
    if (start.getTime() > to) return starts
    if (start.getMonth() % step === 0) starts.push(start)
  }
}

/**
 * Where everything on a series' release line goes, to scale. Pure, so what overlaps is settled here
 * and tested, not measured on the page. Null without a release day to draw.
 */
export function releaseTimeline(
  outlook: Pick<ReleaseOutlookDto, 'releases' | 'windowStart' | 'windowEnd' | 'announcedAt'>,
  words: { today: string; chapter: (label: string) => string; span: (start: number, end: number) => string },
  now = Date.now(),
  lineWidth = NARROWEST,
): Timeline | null {
  const all = outlook.releases ?? []
  if (all.length === 0) return null
  const start = outlook.windowStart ? windowDay(outlook.windowStart).getTime() : null
  const end = outlook.windowEnd ? windowDay(outlook.windowEnd).getTime() : null
  const announced = outlook.announcedAt ? new Date(outlook.announcedAt).getTime() : null
  const to = Math.max(now, end ?? 0, announced ?? 0)
  const releases = daysWithRoom(all, to, end !== null || announced !== null)
  const from = Math.min(windowDay(releases[0].at).getTime(), to - SHORTEST_DAYS * DAY)
  const place = (time: number) => Math.min(1, Math.max(0, (time - from) / (to - from)))

  const labels: TimelineLabel[] = []
  const taken: [number, number][] = []
  /** Adds the label when it has room, moved to the end of the line where it would stick out. */
  const add = (kind: TimelineLabelKind, text: string, at: number): boolean => {
    const width = widthOf(text)
    const x = at * lineWidth
    const align = x < width / 2 ? 'start' : lineWidth - x < width / 2 ? 'end' : 'center'
    const left = align === 'start' ? 0 : align === 'end' ? lineWidth - width : x - width / 2
    const right = left + width
    if (width > lineWidth) return false
    if (taken.some(([l, r]) => left < r + LABEL_GAP && right > l - LABEL_GAP)) return false
    taken.push([left, right])
    labels.push({ kind, text, at: align === 'start' ? 0 : align === 'end' ? 1 : at, align })
    return true
  }

  const today = place(now)
  add('today', words.today, today)
  const span = start !== null && end !== null ? { at: place(start), width: place(end) - place(start) } : null
  if (span && start !== null && end !== null) {
    add('span', words.span(start, end), span.at + span.width / 2)
  }
  if (announced !== null) add('announced', formatRecentDate(announced), place(announced))
  const last = releases[releases.length - 1]
  const lastAt = place(windowDay(last.at).getTime())
  if (last.label !== null) add('last', words.chapter(last.label), lastAt)

  // The closest step whose names have room next to each other.
  const step = [1, 2, 3, 6, 12].find((s) => (s * 30.4 * DAY * lineWidth) / (to - from) >= 58) ?? 12
  const named = (date: Date) => (step === 12 ? String(date.getFullYear()) : monthName(date.getMonth() + 1, 'short'))
  const marks: number[] = []
  const first = new Date(from)
  const firstName =
    step !== 12 && first.getFullYear() !== new Date(now).getFullYear() ? `${named(first)} ${first.getFullYear()}` : named(first)
  add('month', firstName, 0)
  for (const date of monthStarts(from, to, step)) {
    const at = place(date.getTime())
    if (add('month', named(date), at)) marks.push(at)
  }

  return {
    dots: releases.map((release) => ({ at: place(windowDay(release.at).getTime()), release })),
    today,
    span,
    announced: announced === null ? null : place(announced),
    marks,
    labels,
  }
}
