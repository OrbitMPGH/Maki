import { describe, expect, it } from 'vitest'
import type { ReleaseDayDto } from '../../api/releases'
import { formatShortDayRange } from '../../format'
import { NARROWEST, WIDE, releaseTimeline, type Timeline } from './timelineLayout'

const NOW = new Date(2026, 11, 28, 12).getTime()
const iso = (ago: number) => new Date(Date.UTC(2026, 11, 28 - ago)).toISOString()
const daysOn = (...ago: number[]): ReleaseDayDto[] =>
  ago.map((days, i) => ({ at: iso(days), label: String(100 + i), chapters: 1 }))
const every = (days: number, count: number, last: number) =>
  daysOn(...Array.from({ length: count }, (_, i) => last + (count - 1 - i) * days))
const words = { today: 'Today', chapter: (l: string) => `Ch. ${l}`, span: formatShortDayRange }
const line = (
  releases: ReleaseDayDto[],
  rest: { windowStart?: string; windowEnd?: string; announcedAt?: string } = {},
  width = NARROWEST,
) => releaseTimeline({ releases, windowStart: null, windowEnd: null, announcedAt: null, ...rest }, words, NOW, width)

/** Every label as the pixels it takes at the width it was laid out for. */
const boxes = ({ labels }: Timeline, lineWidth: number) =>
  labels
    .map(({ text, at, align }) => {
      const width = text.length * 7
      const x = at * lineWidth
      return align === 'start' ? [x, x + width] : align === 'end' ? [x - width, x] : [x - width / 2, x + width / 2]
    })
    .sort((a, b) => a[0] - b[0])

const linesAt = (width: number): [string, number, Timeline | null][] => ([
  ['two weeks', daysOn(13, 10, 6, 2), { windowStart: iso(-1), windowEnd: iso(-3) }],
  ['a weekly half year', every(7, 24, 3), { windowStart: iso(-3), windowEnd: iso(-5) }],
  ['four years', every(61, 24, 20), { windowStart: iso(-38), windowEnd: iso(-52) }],
  ['bursts', daysOn(118, 116, 114, 82, 81, 78, 47, 45, 43, 16, 14, 12)],
  ['a long silence', every(9, 14, 2600)],
  ['one day, today', daysOn(0)],
  ['an announced day', every(7, 24, 3), { windowStart: iso(-3), windowEnd: iso(-5), announcedAt: iso(-4) }],
  ['a late window', every(7, 12, 11), { windowStart: iso(5), windowEnd: iso(3) }],
] as [string, ReleaseDayDto[], Parameters<typeof line>[1]?][]).map(([name, days, rest]) => [name, width, line(days, rest, width)])
const lines = [...linesAt(NARROWEST), ...linesAt(WIDE)]

describe('releaseTimeline', () => {
  it.each(lines)('keeps its labels apart and on the line: %s, %i px', (_, width, timeline) => {
    const taken = boxes(timeline!, width)
    expect(taken[0][0]).toBeGreaterThanOrEqual(-1)
    expect(taken.at(-1)![1]).toBeLessThanOrEqual(width + 1)
    for (let i = 1; i < taken.length; i++) expect(taken[i][0]).toBeGreaterThan(taken[i - 1][1])
  })

  it.each(lines)('always names today and some time before it: %s, %i px', (_, _width, timeline) => {
    expect(timeline!.labels.filter((l) => l.kind === 'today')).toHaveLength(1)
    expect(timeline!.labels.some((l) => l.kind === 'month')).toBe(true)
  })

  it('places the days to scale', () => {
    const { dots, today } = line(daysOn(100, 50, 0))!
    expect(dots[0].at).toBe(0)
    expect(dots[1].at).toBeCloseTo(0.5, 1)
    expect(today).toBe(1)
  })

  it('drops a release far before the others, which would squeeze them together', () => {
    expect(line([...daysOn(900), ...every(7, 12, 3)])!.dots).toHaveLength(12)
  })

  it('makes room for what is expected, and shows the whole rhythm when nothing is', () => {
    const expected = line(every(7, 24, 6), { windowStart: iso(-1), windowEnd: iso(-3) })!
    expect(expected.dots).toHaveLength(6)
    expect(expected.span!.width).toBeGreaterThan(0.03)
    expect(line(every(7, 24, 6))!.dots).toHaveLength(24)
    expect(line(every(30, 24, 0), { windowStart: iso(-27), windowEnd: iso(-33) }, WIDE)!.labels.map((l) => l.kind)).toContain('span')
  })

  it('draws nothing without a release day', () => {
    expect(line([])).toBeNull()
  })
})
