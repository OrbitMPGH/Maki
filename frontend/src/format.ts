import { i18n } from '@lingui/core'
import { t } from '@lingui/core/macro'

function locale(): string { return i18n.locale || 'en' }

function cached<T>(build: (locale: string) => T): () => T {
  let forLocale: string | null = null
  let value: T
  return () => {
    const current = locale()
    if (forLocale !== current) { value = build(current); forLocale = current }
    return value
  }
}
const decimal = cached((l) => new Intl.NumberFormat(l, { maximumFractionDigits: 1 }))
const twoDecimals = cached((l) => new Intl.NumberFormat(l, { maximumFractionDigits: 2 }))
const integer = cached((l) => new Intl.NumberFormat(l))
const dayAndMonth = cached((l) => new Intl.DateTimeFormat(l, { day: 'numeric', month: 'short' }))
const shortMonth = cached((l) => new Intl.DateTimeFormat(l, { month: 'short' }))
const monthYear = cached((l) => new Intl.DateTimeFormat(l, { month: 'short', year: '2-digit' }))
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
const weekdayDateTime = cached((l) => new Intl.DateTimeFormat(l, { weekday: 'short', day: 'numeric', month: 'short', hour: 'numeric', minute: '2-digit' }))
const percents = cached(() => new Map<number, Intl.NumberFormat>())
const signedDecimals = cached(() => new Map<number, Intl.NumberFormat>())
const signedPercent = cached((l) => new Intl.NumberFormat(l, { style: 'percent', signDisplay: 'exceptZero' }))
const fixedDecimals = cached(() => new Map<number, Intl.NumberFormat>())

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

export function formatNumber(value: number): string { return integer().format(value) }

export function formatList(parts: string[]): string { return typeof Intl.ListFormat === 'function' ? new Intl.ListFormat(locale()).format(parts) : parts.join(', ') }

export function formatDecimal(value: number): string { return decimal().format(value) }

export function formatSeconds(value: number): string { return value < 1 ? twoDecimals().format(value) : decimal().format(value) }

export function formatBytes(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined) return '-'
  if (bytes <= 0) return '0 B'
  const units = ['B', 'KB', 'MB', 'GB', 'TB']
  const unit = Math.min(units.length - 1, Math.max(0, Math.floor(Math.log(bytes) / Math.log(1024))))
  const value = bytes / 1024 ** unit
  const rendered = value >= 100 || unit === 0 ? integer().format(Math.round(value)) : decimal().format(value)
  return `${rendered} ${units[unit]}`
}

export function formatDate(value: string | number | Date): string { const date = new Date(value); return Number.isNaN(date.getTime()) ? '' : dateOnly().format(date) }

export function formatRecentDate(value: string | number | Date): string {
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return ''
  return date.getFullYear() === new Date().getFullYear() ? dayAndMonth().format(date) : dateOnly().format(date)
}

export function formatCalendarDate(value: string | number | Date): string { const date = new Date(value); return Number.isNaN(date.getTime()) ? '' : calendarDate().format(date) }

export function formatWeekdayDate(value: string | number | Date): string { const date = new Date(value); return Number.isNaN(date.getTime()) ? '' : weekdayDate().format(date) }

export function formatWeekdayDateTime(value: string | number | Date): string {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : unbrokenTime(weekdayDateTime(), date)
}

export function formatDayRange(start: string | number | Date, end: string | number | Date): string {
  const from = new Date(start)
  const to = new Date(end)
  if (Number.isNaN(from.getTime()) || Number.isNaN(to.getTime())) return ''
  return from.toDateString() === to.toDateString() ? weekdayDate().format(from) : weekdayDate().formatRange(from, to)
}

export function parseDay(day: string): Date { const [y, m, d] = day.split('-').map(Number); return new Date(y, (m || 1) - 1, d || 1) }

export function formatWeekRange(monday: string, long = false): string {
  const from = parseDay(monday)
  if (Number.isNaN(from.getTime())) return ''
  const to = new Date(from.getFullYear(), from.getMonth(), from.getDate() + 6)
  return (long ? dateOnly() : dayAndMonth()).formatRange(from, to)
}

export function formatDay(day: string): string { const date = parseDay(day); return Number.isNaN(date.getTime()) ? '' : dateOnly().format(date) }

export function formatDateTime(value: string | number | Date): string { const date = new Date(value); return Number.isNaN(date.getTime()) ? '' : unbrokenTime(dateAndTime(), date) }

export function formatTime(value: string | number | Date): string { const date = new Date(value); return Number.isNaN(date.getTime()) ? '' : unbrokenTime(timeOnly(), date) }

export function formatTimeWithSeconds(value: string | number | Date): string {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : unbrokenTime(timeWithSeconds(), date)
}

export function monthName(month: number, style: 'short' | 'long' = 'long'): string {
  if (!Number.isInteger(month) || month < 1 || month > 12) return ''
  const date = new Date(2001, month - 1, 1)
  return (style === 'short' ? shortMonth() : longMonth()).format(date)
}

export function weekdayName(index: number, style: 'narrow' | 'short' | 'long' = 'long'): string {
  if (!Number.isInteger(index) || index < 0 || index > 6) return ''
  const date = new Date(2001, 0, 1 + index)
  return (style === 'narrow' ? narrowWeekday() : style === 'short' ? shortWeekday() : longWeekday()).format(date)
}

export function formatHour(hour: number): string { const h = ((Math.trunc(hour) % 24) + 24) % 24; return unbrokenTime(hourOnly(), new Date(2001, 0, 1, h, 0)) }

export function formatPercent(fraction: number, digits = 0): string {
  const formats = percents()
  let format = formats.get(digits)
  if (!format) { format = new Intl.NumberFormat(locale(), { style: 'percent', minimumFractionDigits: digits, maximumFractionDigits: digits }); formats.set(digits, format) }
  return format.format(fraction)
}

export function formatSignedPercent(fraction: number): string { return signedPercent().format(fraction) }

export function formatSignedDecimal(value: number, digits = 1): string {
  const formats = signedDecimals()
  let format = formats.get(digits)
  if (!format) { format = new Intl.NumberFormat(locale(), { signDisplay: 'exceptZero', minimumFractionDigits: digits, maximumFractionDigits: digits }); formats.set(digits, format) }
  return format.format(value)
}

export function formatFixedDecimal(value: number, digits = 1): string {
  const formats = fixedDecimals()
  let format = formats.get(digits)
  if (!format) { format = new Intl.NumberFormat(locale(), { minimumFractionDigits: digits, maximumFractionDigits: digits }); formats.set(digits, format) }
  return format.format(value)
}

export function formatMonthBucket(bucket: string): string {
  const [year, month] = bucket.split('-').map(Number)
  if (!Number.isInteger(year) || !Number.isInteger(month) || month < 1 || month > 12) return bucket
  return monthYear().format(new Date(year, month - 1, 1))
}

export function formatDayBucket(bucket: string): string {
  const [year, month, day] = bucket.split('-').map(Number)
  if (!year || !month || !day) return bucket
  return dayAndMonth().format(new Date(year, month - 1, day))
}

export function formatStatsBucket(bucket: string): string { return bucket.split('-').length === 2 ? formatMonthBucket(bucket) : formatDayBucket(bucket) }

export function formatReadingTime(seconds: number): string {
  const s = (n: number) => t`${n}s`
  const m = (n: number) => t`${n}m`
  const h = (n: number) => t`${n}h`
  if (seconds < 60) return s(Math.max(0, Math.round(seconds)))
  const hours = Math.floor(seconds / 3600)
  const minutes = Math.round((seconds % 3600) / 60)
  if (minutes === 60) return h(hours + 1)
  if (hours === 0) return m(minutes)
  return minutes === 0 ? h(hours) : `${h(hours)} ${m(minutes)}`
}

export function formatTimeSpent(seconds: number): string {
  if (seconds > 0 && seconds < 60) return t`<1m`
  return formatReadingTime(seconds)
}

export function chapterLabel(chapterNumber: number | string, volume?: number | string | null): string {
  return volume != null && volume !== '' ? t`Vol. ${volume} Ch. ${chapterNumber}` : t`Ch. ${chapterNumber}`
}

export function chapterRangeLabel(start: number | string, end: number | string): string { return String(start) === String(end) ? t`Ch. ${start}` : t`Ch. ${start}–${end}` }
const SERVER_CHAPTER = /^(?:Vol\.\s*(\d+)\s+)?Ch\.\s*(\S+)$/
const SERVER_VOLUME = /^Vol\.\s*(\d+)$/

export function serverChapterLabel(label: string, withVolume = true): string {
  const chapter = SERVER_CHAPTER.exec(label)
  if (chapter) return chapterLabel(chapter[2], withVolume ? chapter[1] : null)
  const volume = SERVER_VOLUME.exec(label)
  if (volume) { const volumeNumber = volume[1]; return t`Vol. ${volumeNumber}` }
  return label
}
