import { i18n } from '@lingui/core'
import { t } from '@lingui/core/macro'

const UNITS: [Intl.RelativeTimeFormatUnit, number][] = [['year', 365 * 24 * 60 * 60], ['month', 30 * 24 * 60 * 60], ['day', 24 * 60 * 60], ['hour', 60 * 60], ['minute', 60]]
let formatFor: string | null = null
const formats = new Map<Intl.RelativeTimeFormatStyle, Intl.RelativeTimeFormat>()

function formatter(style: Intl.RelativeTimeFormatStyle): Intl.RelativeTimeFormat {
  const locale = i18n.locale || 'en'
  if (formatFor !== locale) { formats.clear(); formatFor = locale }
  let format = formats.get(style)
  if (!format) { format = new Intl.RelativeTimeFormat(locale, { numeric: style === 'narrow' ? 'always' : 'auto', style }); formats.set(style, format) }
  return format
}

export function yesterday(): string { return formatter('long').format(-1, 'day') }

export function relativeTime(iso: string, style: Intl.RelativeTimeFormatStyle = 'long', now = Date.now()): string {
  const then = new Date(iso).getTime()
  if (Number.isNaN(then)) return ''
  const seconds = (then - now) / 1000
  const magnitude = Math.abs(seconds)
  if (magnitude < 60) return t`just now`
  for (let i = 0; i < UNITS.length; i++) {
    const [unit, size] = UNITS[i]
    if (magnitude < size) continue
    const value = Math.round(seconds / size)
    if (i > 0 && Math.abs(value) >= Math.round(UNITS[i - 1][1] / size)) {
      const [larger, largerSize] = UNITS[i - 1]
      return formatter(style).format(Math.round(seconds / largerSize), larger)
    }
    return formatter(style).format(value, unit)
  }
  return t`just now`
}
const HOUR_MS = 60 * 60 * 1000
const DAY_MS = 24 * HOUR_MS

function calendarDays(then: Date, now: Date): number {
  const start = new Date(then.getFullYear(), then.getMonth(), then.getDate()).getTime()
  const end = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime()
  return Math.round((end - start) / DAY_MS)
}

export function shortStamp(iso: string, older: (iso: string) => string, now = Date.now()): string {
  const then = new Date(iso)
  const ms = now - then.getTime()
  if (Number.isNaN(ms)) return ''
  if (Math.abs(ms) >= 7 * DAY_MS) return older(iso)
  if (ms < 0) return relativeTime(iso, 'narrow', now)
  const days = calendarDays(then, new Date(now))
  if (days === 0) { return ms < HOUR_MS ? relativeTime(iso, 'narrow', now) : formatter('narrow').format(-Math.floor(ms / HOUR_MS), 'hour') }
  if (days === 1) return yesterday()
  return formatter('narrow').format(-days, 'day')
}
