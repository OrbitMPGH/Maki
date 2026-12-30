import { i18n } from '@lingui/core'
import { t } from '@lingui/core/macro'

/**
 * Number, date and size formatting, all bound to the active interface language.
 *
 * Everything here used to be either a `toLocale*` call taking the browser's locale implicitly, or a
 * hand-rolled English helper. Neither survives a language setting: the browser's locale is not the
 * one the user picked, and an English month name is an English month name whatever the rest of the
 * page says.
 *
 * `Intl` formatters are expensive enough to be worth caching and cheap enough not to be worth
 * caching cleverly, so each is memoised against the locale it was built for and rebuilt when that
 * changes.
 */

function locale(): string {
  return i18n.locale || 'en'
}

function cached<T>(build: (locale: string) => T): () => T {
  let forLocale: string | null = null
  let value: T
  return () => {
    const current = locale()
    if (forLocale !== current) {
      value = build(current)
      forLocale = current
    }
    return value
  }
}

const decimal = cached((l) => new Intl.NumberFormat(l, { maximumFractionDigits: 1 }))
const twoDecimals = cached((l) => new Intl.NumberFormat(l, { maximumFractionDigits: 2 }))
const integer = cached((l) => new Intl.NumberFormat(l))
const dayAndMonth = cached((l) => new Intl.DateTimeFormat(l, { day: 'numeric', month: 'short' }))
const dayAndLongMonth = cached((l) => new Intl.DateTimeFormat(l, { day: 'numeric', month: 'long' }))
const shortMonth = cached((l) => new Intl.DateTimeFormat(l, { month: 'short' }))
const monthYear = cached((l) => new Intl.DateTimeFormat(l, { month: 'short', year: '2-digit' }))
const longMonthYear = cached((l) => new Intl.DateTimeFormat(l, { month: 'long', year: 'numeric' }))
const longMonth = cached((l) => new Intl.DateTimeFormat(l, { month: 'long' }))
const dateOnly = cached((l) => new Intl.DateTimeFormat(l, { dateStyle: 'medium' }))
const calendarDate = cached((l) => new Intl.DateTimeFormat(l, { dateStyle: 'medium', timeZone: 'UTC' }))
const dateAndTime = cached((l) => new Intl.DateTimeFormat(l, { dateStyle: 'medium', timeStyle: 'short' }))
const timeOnly = cached((l) => new Intl.DateTimeFormat(l, { timeStyle: 'short' }))
const timeWithSeconds = cached((l) => new Intl.DateTimeFormat(l, { timeStyle: 'medium' }))
const shortWeekday = cached((l) => new Intl.DateTimeFormat(l, { weekday: 'short' }))
const longWeekday = cached((l) => new Intl.DateTimeFormat(l, { weekday: 'long' }))
const narrowWeekday = cached((l) => new Intl.DateTimeFormat(l, { weekday: 'narrow' }))
const hourOnly = cached((l) => new Intl.DateTimeFormat(l, { hour: 'numeric', minute: '2-digit' }))
const weekdayDate = cached((l) => new Intl.DateTimeFormat(l, { weekday: 'short', day: 'numeric', month: 'short' }))
const longWeekdayDate = cached((l) => new Intl.DateTimeFormat(l, { weekday: 'long', day: 'numeric', month: 'long' }))
const longWeekdayDateYear = cached(
  (l) => new Intl.DateTimeFormat(l, { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' }),
)
const longMonthYear = cached((l) => new Intl.DateTimeFormat(l, { month: 'long', year: 'numeric' }))
const weekdayDateTime = cached(
  (l) => new Intl.DateTimeFormat(l, { weekday: 'short', day: 'numeric', month: 'short', hour: 'numeric', minute: '2-digit' }),
)
const percents = cached(() => new Map<number, Intl.NumberFormat>())
const signedDecimals = cached(() => new Map<number, Intl.NumberFormat>())
const signedPercent = cached((l) => new Intl.NumberFormat(l, { style: 'percent', signDisplay: 'exceptZero' }))
const fixedDecimals = cached(() => new Map<number, Intl.NumberFormat>())

/**
 * A clock time with the space beside "AM"/"PM" made non-breaking. Chrome writes a plain space there,
 * and a narrow figure or sentence then set "12:00" at the end of one line and "PM" on the next.
 */
function unbrokenTime(format: Intl.DateTimeFormat, date: Date): string {
  const parts = format.formatToParts(date)
  return parts
    .map((p, i) =>
      p.type === 'literal' && (parts[i - 1]?.type === 'dayPeriod' || parts[i + 1]?.type === 'dayPeriod')
        ? p.value.replace(/\s/g, '\u00a0')
        : p.value,
    )
    .join('')
}

/** "1 234" / "1,234", whichever the language groups with. */
export function formatNumber(value: number): string {
  return integer().format(value)
}

/** "A, B and C" in the active language. */
export function formatList(parts: string[]): string {
  return typeof Intl.ListFormat === 'function' ? new Intl.ListFormat(locale()).format(parts) : parts.join(', ')
}

/** Up to one decimal in the active language: "2.5" or "2,5", and "3" rather than "3.0". */
export function formatDecimal(value: number): string {
  return decimal().format(value)
}

/** Seconds as a number: two decimals under a second ("0.31"), one from there ("1.2"), in the active language. */
export function formatSeconds(value: number): string {
  return value < 1 ? twoDecimals().format(value) : decimal().format(value)
}

/**
 * "1.5 GB", "512 MB", "0 B". Binary units with decimal names, which is what every desktop OS shows
 * and therefore what a size here is compared against; the three copies this replaces were split
 * between KB and KiB for the same 1024 divisor.
 *
 * Whole numbers past 100 because "512.0 MB" is three characters of noise, and the decimal separator
 * comes from the language, so Swedish reads "1,5 GB".
 */
export function formatBytes(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined) return '-'
  if (bytes <= 0) return '0 B'

  const units = ['B', 'KB', 'MB', 'GB', 'TB']
  // Clamped at both ends. A value under 1 (a transfer rate of 0.4 B/s on a stalled download, say)
  // gives a negative exponent, and units[-1] is undefined rather than out of range, so it renders
  // as "410 undefined" instead of failing.
  const unit = Math.min(units.length - 1, Math.max(0, Math.floor(Math.log(bytes) / Math.log(1024))))
  const value = bytes / 1024 ** unit
  const rendered = value >= 100 || unit === 0 ? integer().format(Math.round(value)) : decimal().format(value)
  return `${rendered} ${units[unit]}`
}

/** "15 Sep 2026". */
export function formatDate(value: string | number | Date): string {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : dateOnly().format(date)
}

/** "15 Sep" within the current year, "15 Sep 2025" before it. For dates that are nearly always recent. */
export function formatRecentDate(value: string | number | Date): string {
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return ''
  return date.getFullYear() === new Date().getFullYear() ? dayAndMonth().format(date) : dateOnly().format(date)
}

/**
 * "15 Sep 2026" for a day with no time of day, such as a chapter's release date. The server stamps
 * those as midnight UTC, so the viewer's zone would show the previous day anywhere west of Greenwich.
 * Sources that store a real timestamp for it now show the UTC day instead of the viewer's.
 */
export function formatCalendarDate(value: string | number | Date): string {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : calendarDate().format(date)
}

/** "Fri 24 Oct", in the viewer's zone. */
export function formatWeekdayDate(value: string | number | Date): string {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : weekdayDate().format(date)
}

/** "Fri 24 Oct, 16:00", in the viewer's zone. */
export function formatWeekdayDateTime(value: string | number | Date): string {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : unbrokenTime(weekdayDateTime(), date)
}

/**
 * The day a release window starts or ends on, here. Windows are counted on from the last release, which is a
 * real moment from some sources and a bare date from others, sent as midnight UTC. That date is the same everywhere.
 */
export function windowDay(value: string | number | Date): Date {
  const date = new Date(value)
  return date.getTime() % 86_400_000 === 0
    ? new Date(date.getUTCFullYear(), date.getUTCMonth(), date.getUTCDate())
    : date
}

/** "Fri 24 Oct to Sun 26 Oct" as the language writes a range, collapsing to one day when both fall on it. */
export function formatDayRange(start: string | number | Date, end: string | number | Date): string {
  const from = windowDay(start)
  const to = windowDay(end)
  if (Number.isNaN(from.getTime()) || Number.isNaN(to.getTime())) return ''
  return from.toDateString() === to.toDateString() ? weekdayDate().format(from) : weekdayDate().formatRange(from, to)
}

/** "Dec 28 – 30", for a label with little room beside the range written out. */
export function formatShortDayRange(start: number, end: number): string {
  return start === end ? dayAndMonth().format(start) : dayAndMonth().formatRange(start, end)
}

/** A yyyy-MM-dd day as a local date, so no zone moves it to the day before. */
export function parseDay(day: string): Date {
  const [y, m, d] = day.split('-').map(Number)
  return new Date(y, (m || 1) - 1, d || 1)
}

/** "14-20 Dec" for the week starting on `monday` (yyyy-MM-dd), with the year when `long`. */
export function formatWeekRange(monday: string, long = false): string {
  const from = parseDay(monday)
  if (Number.isNaN(from.getTime())) return ''
  const to = new Date(from.getFullYear(), from.getMonth(), from.getDate() + 6)
  return (long ? dateOnly() : dayAndMonth()).formatRange(from, to)
}

/** "14 December", for a day whose year is already on screen. */
export function formatLongDay(date: Date): string {
  return dayAndLongMonth().format(date)
}

/** "19 July to 26 December" as the language writes a range. */
export function formatLongDayRange(from: Date, to: Date): string {
  return dayAndLongMonth().formatRange(from, to)
}

/** "14 Dec 2026" for a yyyy-MM-dd day. */
export function formatDay(day: string): string {
  const date = parseDay(day)
  return Number.isNaN(date.getTime()) ? '' : dateOnly().format(date)
}

/** "15 Sep 2026, 16:45". */
export function formatDateTime(value: string | number | Date): string {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : unbrokenTime(dateAndTime(), date)
}

/** "16:45", or "4:45 PM" where that is the convention. */
export function formatTime(value: string | number | Date): string {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : unbrokenTime(timeOnly(), date)
}

/** "16:45:09", for log lines. */
export function formatTimeWithSeconds(value: string | number | Date): string {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : unbrokenTime(timeWithSeconds(), date)
}

/**
 * Month name for a 1-based month number. Replaces two hand-maintained English `MONTHS` arrays that
 * had drifted into separate copies of the same twelve strings.
 */
export function monthName(month: number, style: 'short' | 'long' = 'long'): string {
  if (!Number.isInteger(month) || month < 1 || month > 12) return ''
  // Local time, not UTC. The formatters below have no time zone, so they render in the viewer's,
  // and a UTC midnight on the 1st is still the previous month anywhere west of Greenwich: in Los
  // Angeles this returned December for January, and so on down the year.
  // Any non-leap year works; only the month is read back out.
  const date = new Date(2001, month - 1, 1)
  return (style === 'short' ? shortMonth() : longMonth()).format(date)
}

/** Weekday name with Monday as 0, the order the stats endpoints send weekdays in. */
export function weekdayName(index: number, style: 'narrow' | 'short' | 'long' = 'long'): string {
  if (!Number.isInteger(index) || index < 0 || index > 6) return ''
  // 1 January 2001 was a Monday.
  const date = new Date(2001, 0, 1 + index)
  return (style === 'narrow' ? narrowWeekday() : style === 'short' ? shortWeekday() : longWeekday()).format(date)
}

/** An hour of the day, 0-23, as a clock time: "22:00", or "10:00 PM" where that is the convention. */
export function formatHour(hour: number): string {
  const h = ((Math.trunc(hour) % 24) + 24) % 24
  return unbrokenTime(hourOnly(), new Date(2001, 0, 1, h, 0))
}

/** A 0..1 fraction as a percentage in the active language: "62%", "62 %", "%62". */
export function formatPercent(fraction: number, digits = 0): string {
  const formats = percents()
  let format = formats.get(digits)
  if (!format) {
    format = new Intl.NumberFormat(locale(), {
      style: 'percent',
      minimumFractionDigits: digits,
      maximumFractionDigits: digits,
    })
    formats.set(digits, format)
  }
  return format.format(fraction)
}

/** A 0..1 change as a whole percentage with a sign: "+12%", "-3%", and "0%" once it rounds to nothing. */
export function formatSignedPercent(fraction: number): string {
  return signedPercent().format(fraction)
}

/** A signed one-decimal number: "+4.2", "-1.0", "0.0". The sign is whatever `Intl` produces. */
export function formatSignedDecimal(value: number, digits = 1): string {
  const formats = signedDecimals()
  let format = formats.get(digits)
  if (!format) {
    format = new Intl.NumberFormat(locale(), {
      signDisplay: 'exceptZero',
      minimumFractionDigits: digits,
      maximumFractionDigits: digits,
    })
    formats.set(digits, format)
  }
  return format.format(value)
}

/** A number with exactly `digits` decimals in the language's own separator: "7.0", "7,0". */
export function formatFixedDecimal(value: number, digits = 1): string {
  const formats = fixedDecimals()
  let format = formats.get(digits)
  if (!format) {
    format = new Intl.NumberFormat(locale(), { minimumFractionDigits: digits, maximumFractionDigits: digits })
    formats.set(digits, format)
  }
  return format.format(value)
}

/** "2026-03" as the stats buckets carry it, rendered "Mar 26" or in the language's own order. */
export function formatMonthBucket(bucket: string): string {
  const [year, month] = bucket.split('-').map(Number)
  if (!Number.isInteger(year) || !Number.isInteger(month) || month < 1 || month > 12) return bucket
  // Local time for the same reason as monthName.
  return monthYear().format(new Date(year, month - 1, 1))
}

/** "November 2026". `month` is 1 to 12. */
export const formatLongMonthYear = (year: number, month: number): string => longMonthYear().format(new Date(year, month - 1, 1))

/** "2026-03-14" as the stats buckets carry it, rendered "14 Mar" or "Mar 14" by language. */
export function formatDayBucket(bucket: string): string {
  const [year, month, day] = bucket.split('-').map(Number)
  if (!year || !month || !day) return bucket
  return dayAndMonth().format(new Date(year, month - 1, day))
}

/** Either stats bucket shape: "2026-03" as a month, "2026-03-14" as a day. */
export function formatStatsBucket(bucket: string): string {
  return bucket.split('-').length === 2 ? formatMonthBucket(bucket) : formatDayBucket(bucket)
}

/** Either stats bucket in full, for a heading: "Friday, December 18", with the year when it isn't this one, or "December 2026". */
export function formatLongBucket(bucket: string): string {
  const [year, month, day] = bucket.split('-').map(Number)
  if (!year || !month) return bucket
  if (!day) return longMonthYear().format(new Date(year, month - 1, 1))
  const date = new Date(year, month - 1, day)
  return (year === new Date().getFullYear() ? longWeekdayDate() : longWeekdayDateYear()).format(date)
}

/**
 * Reading time as a person would say it: "4h 20m", "35m", "48s". Minutes are dropped once the
 * figure is whole hours, because "12h 0m" reads like a stopwatch rather than an answer.
 *
 * The unit letters are translated rather than hardcoded: "h" and "m" happen to travel, but they are
 * not universal and a language that writes "t" for hours should be able to.
 */
export function formatReadingTime(seconds: number): string {
  const s = (n: number) => t`${n}s`
  const m = (n: number) => t`${n}m`
  const h = (n: number) => t`${n}h`

  if (seconds < 60) return s(Math.max(0, Math.round(seconds)))

  const hours = Math.floor(seconds / 3600)
  const minutes = Math.round((seconds % 3600) / 60)
  // 59m30s rounds to 60 minutes; carry it rather than printing "60m" or "3h 60m".
  if (minutes === 60) return h(hours + 1)
  if (hours === 0) return m(minutes)
  return minutes === 0 ? h(hours) : `${h(hours)} ${m(minutes)}`
}

/**
 * Time spent reading, as a total: "4h 20m", "35m", "<1m". Seconds only matter for a pace or a
 * timer; as a total, "4s" reads like a bug. Use `formatReadingTime` where seconds carry meaning.
 */
export function formatTimeSpent(seconds: number): string {
  if (seconds > 0 && seconds < 60) return t`<1m`
  return formatReadingTime(seconds)
}

/** "Ch. 38", or "Vol. 10 Ch. 98" when the volume is worth naming. */
export function chapterLabel(chapterNumber: number | string, volume?: number | string | null): string {
  return volume != null && volume !== '' ? t`Vol. ${volume} Ch. ${chapterNumber}` : t`Ch. ${chapterNumber}`
}

/** "Ch. 1–46", or "Ch. 12" when both ends are the same chapter. */
export function chapterRangeLabel(start: number | string, end: number | string): string {
  return String(start) === String(end) ? t`Ch. ${start}` : t`Ch. ${start}–${end}`
}

const SERVER_CHAPTER = /^(?:Vol\.\s*(\d+)\s+)?Ch\.\s*(\S+)$/
const SERVER_VOLUME = /^Vol\.\s*(\d+)$/

/**
 * A label the server rendered ("Vol.3 Ch.12", "Ch.10.5", "Vol.4") in the house form. Anything else,
 * such as a one-shot's own title, comes back unchanged. `withVolume: false` keeps only the chapter,
 * for a cover chip where the number alone already places it.
 */
export function serverChapterLabel(label: string, withVolume = true): string {
  const chapter = SERVER_CHAPTER.exec(label)
  if (chapter) return chapterLabel(chapter[2], withVolume ? chapter[1] : null)
  const volume = SERVER_VOLUME.exec(label)
  if (volume) {
    const volumeNumber = volume[1]
    return t`Vol. ${volumeNumber}`
  }
  return label
}
