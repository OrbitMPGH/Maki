import { describe, expect, it } from 'vitest'
import { shortStamp } from '../components/ui/time'

const older = () => 'a date'
// Local time, so the calendar-day boundaries hold in any time zone.
const at = (day: number, hour: number, minute = 0) => new Date(2026, 11, day, hour, minute).getTime()
const iso = (ms: number) => new Date(ms).toISOString()

describe('shortStamp', () => {
  it('says yesterday for any hour of the previous date', () => {
    expect(shortStamp(iso(at(8, 0, 5)), older, at(9, 23, 50))).toBe('yesterday')
    expect(shortStamp(iso(at(8, 23, 50)), older, at(9, 0, 5))).toBe('yesterday')
  })

  it('counts two calendar days back as 2d, even 46 hours ago', () => {
    // Mon 03:00 seen at Wed 01:00.
    expect(shortStamp(iso(at(7, 3)), older, at(9, 1))).toBe('2d ago')
  })

  it('keeps earlier today in hours, never rounding up to a day', () => {
    // 23h30m ago, still the same date.
    expect(shortStamp(iso(at(9, 0, 10)), older, at(9, 23, 40))).toBe('23h ago')
    expect(shortStamp(iso(at(9, 10)), older, at(9, 13, 45))).toBe('3h ago')
  })

  it('keeps the sign of a future stamp', () => {
    expect(shortStamp(iso(at(10, 12)), older, at(9, 0))).toBe('in 2d')
    expect(shortStamp(iso(at(10, 12)), older, at(9, 10))).toBe('in 1d')
    expect(shortStamp(iso(at(10, 12)), older, at(9, 10))).not.toBe('yesterday')
  })

  it('hands a week or more to the date form', () => {
    expect(shortStamp(iso(at(1, 12)), older, at(9, 12))).toBe('a date')
    expect(shortStamp(iso(at(3, 12)), older, at(9, 12))).toBe('6d ago')
  })
})
