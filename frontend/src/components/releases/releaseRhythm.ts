import type { ReleaseOutlookDto } from '../../api/releases'
import { windowDay } from '../../format'

const DAY = 86_400_000
const daysBetween = (from: number, to: number) => Math.max(0, Math.round((to - from) / DAY))

/** What the release days show when there is no window to draw. Days, months and years are whole ones. */
export type ReleaseRhythm =
  | { kind: 'quiet'; unit: 'days' | 'months' | 'years'; count: number }
  /** Several releases close together, then up to `longest` days without one. */
  | { kind: 'bursts'; longest: number }
  | { kind: 'uneven'; shortest: number; longest: number }
  | { kind: 'fewDays' }
  /** No source gives a release date Maki can trust. */
  | { kind: 'noDays' }
  /** Nothing looks for new chapters, so nobody knows whether some came since. */
  | { kind: 'unseen' }

/** A gap this long is a pause, whatever the rhythm before it. */
const PAUSE_DAYS = 14
/** Quieter than this and the silence says more than the rhythm before it. */
const QUIET_DAYS = 60

export function releaseRhythm(
  outlook: Pick<ReleaseOutlookDto, 'state' | 'releases' | 'lastRelease' | 'refreshing' | 'lastCheckAt'>,
  now = Date.now(),
): ReleaseRhythm {
  const days = (outlook.releases ?? []).map((r) => windowDay(r.at).getTime())
  const last = days.at(-1) ?? (outlook.lastRelease ? windowDay(outlook.lastRelease).getTime() : null)
  if (last === null) return { kind: 'noDays' }

  const gaps = days.slice(1).map((day, i) => Math.max(1, daysBetween(days[i], day)))
  const sorted = [...gaps].sort((a, b) => a - b)
  const median = sorted[Math.floor(sorted.length / 2)] ?? 0
  // Silence counts only for as long as somebody listened.
  const heard = outlook.refreshing ? now : outlook.lastCheckAt ? new Date(outlook.lastCheckAt).getTime() : last
  const silent = daysBetween(last, new Date(heard).setHours(0, 0, 0, 0))
  if ((outlook.state === 'Stalled' && outlook.refreshing) || silent > Math.max(QUIET_DAYS, 3 * median)) return quietFor(silent)
  if (outlook.state === 'Unknown' || gaps.length < 3) return { kind: 'fewDays' }

  const longest = sorted[sorted.length - 1]
  const pauses = gaps.filter((gap) => gap >= Math.max(PAUSE_DAYS, 3 * median))
  if (pauses.length >= 2 && median <= 7) return { kind: 'bursts', longest }
  return outlook.refreshing ? { kind: 'uneven', shortest: sorted[0], longest } : { kind: 'unseen' }
}

function quietFor(days: number): ReleaseRhythm {
  if (days < 60) return { kind: 'quiet', unit: 'days', count: Math.max(1, days) }
  const months = Math.floor(days / 30.4)
  return months < 24
    ? { kind: 'quiet', unit: 'months', count: months }
    : { kind: 'quiet', unit: 'years', count: Math.floor(days / 365.25) }
}
