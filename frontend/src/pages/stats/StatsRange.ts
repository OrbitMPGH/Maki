import { msg, t as now } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { monthName } from '../../format'

export type RangePreset = '30d' | 'month' | '90d' | '12m' | 'year' | 'all'
export interface DateRange { from: string; to: string }

export const RANGE_OPTIONS: { value: RangePreset; label: MessageDescriptor; short: MessageDescriptor }[] = [
  { value: '30d', label: msg`30 days`, short: msg({ message: '30d', comment: 'Abbreviated "30 days", a Stats range button on a phone' }) },
  { value: 'month', label: msg`This month`, short: msg`Month` },
  { value: '90d', label: msg`90 days`, short: msg({ message: '90d', comment: 'Abbreviated "90 days", a Stats range button on a phone' }) },
  { value: '12m', label: msg`12 months`, short: msg({ message: '12m', comment: 'Abbreviated "12 months", a Stats range button on a phone' }) },
  { value: 'year', label: msg`Year`, short: msg`Year` },
  { value: 'all', label: msg`All time`, short: msg`All` },
]

const pad = (n: number) => String(n).padStart(2, '0')

/** Local calendar date as yyyy-MM-dd (not UTC). */
export function isoDate(d: Date): string {
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`
}

function daysAgo(days: number): Date {
  const d = new Date()
  d.setDate(d.getDate() - days)
  return d
}

export function calendarRange(year: number, month: number | null): DateRange {
  if (month === null) return { from: `${year}-01-01`, to: `${year}-12-31` }
  const mm = pad(month)
  return { from: `${year}-${mm}-01`, to: `${year}-${mm}-${pad(new Date(year, month, 0).getDate())}` }
}

export function resolveRange(preset: RangePreset, year: number, month: number | null, earliestYear: number): DateRange {
  const nowDate = new Date()
  const today = isoDate(nowDate)
  switch (preset) {
    case '30d': return { from: isoDate(daysAgo(29)), to: today }
    case 'month': return { from: isoDate(new Date(nowDate.getFullYear(), nowDate.getMonth(), 1)), to: today }
    case '90d': return { from: isoDate(daysAgo(89)), to: today }
    case '12m': {
      nowDate.setFullYear(nowDate.getFullYear() - 1)
      nowDate.setDate(nowDate.getDate() + 1)
      return { from: isoDate(nowDate), to: today }
    }
    case 'year': return calendarRange(year, month)
    case 'all': return { from: `${earliestYear}-01-01`, to: today }
  }
}

function sameDayEarlier(d: Date, years: number, months: number): Date {
  const first = new Date(d.getFullYear() - years, d.getMonth() - months, 1)
  const lastDay = new Date(first.getFullYear(), first.getMonth() + 1, 0).getDate()
  return new Date(first.getFullYear(), first.getMonth(), Math.min(d.getDate(), lastDay))
}

export function previousRange(preset: RangePreset, range: DateRange): DateRange | null {
  if (preset === 'all') return null
  const from = new Date(`${range.from}T00:00:00`)
  const to = new Date(`${range.to}T00:00:00`)
  if (preset === 'month' || preset === 'year') {
    const today = new Date(`${isoDate(new Date())}T00:00:00`)
    const end = to > today ? today : to
    if (end < from) return null
    const wholeYear = range.from.endsWith('-01-01') && range.to.endsWith('-12-31')
    const [years, months] = wholeYear ? [1, 0] : [0, 1]
    return { from: isoDate(sameDayEarlier(from, years, months)), to: isoDate(sameDayEarlier(end, years, months)) }
  }
  const days = Math.round((to.getTime() - from.getTime()) / 86_400_000) + 1
  const prevTo = new Date(from)
  prevTo.setDate(prevTo.getDate() - 1)
  const prevFrom = new Date(prevTo)
  prevFrom.setDate(prevFrom.getDate() - (days - 1))
  return { from: isoDate(prevFrom), to: isoDate(prevTo) }
}

export function delta(current: number, previous: number): number | null {
  return previous === 0 ? null : (current - previous) / previous
}

export function rangeLabel(preset: RangePreset, year: number, month: number | null): string {
  switch (preset) {
    case '30d': return now`the last 30 days`
    case 'month': return now`this month`
    case '90d': return now`the last 90 days`
    case '12m': return now`the last 12 months`
    case 'year': {
      if (month === null) return String(year)
      const name = monthName(month)
      return now`${name} ${year}`
    }
    case 'all': return now`all time`
  }
}
