import type { ScrobbleConnection, TrackerStanding } from '../api/hooks'

export type TrackerState =
  /** The site let go of the sign-in, or refuses the saved details. */
  | { kind: 'signed-out' }
  | { kind: 'refused' }
  /** Reading isn't sent to this one, by choice. */
  | { kind: 'off' }
  /** The counts aren't here yet. */
  | { kind: 'pending' }
  | { kind: 'failed'; count: number }
  | { kind: 'not-found'; count: number }
  /** It refuses calls for a while, and Maki goes on by itself after that. */
  | { kind: 'busy'; until: string }
  | { kind: 'to-send'; count: number }
  | { kind: 'nothing' }
  | { kind: 'in-step' }

type Facts = Pick<ScrobbleConnection, 'service' | 'configured' | 'connected' | 'oAuth' | 'savedDetails' | 'backOffUntil' | 'syncReading'>

const backsOff = (c: Pick<ScrobbleConnection, 'backOffUntil'>, now: number) =>
  c.backOffUntil != null && new Date(c.backOffUntil).getTime() > now

/** Whether it is this person's: connected, or once connected. The rest is only what Maki could work with. */
export const isOwnTracker = (c: Facts): boolean =>
  c.service === 'kavita' ? c.configured : c.connected || (c.configured && c.savedDetails === true)

/**
 * Whose icons stand on a series' main line, and which of them are pale because nothing went there. A tracker that
 * is behind, ahead or failed has a line of its own under it, so it never stands here as well.
 */
export function mainLineTrackers(
  own: readonly string[],
  sent: { main: readonly string[]; others: readonly string[]; failed: readonly string[] },
): { services: string[]; without: ReadonlySet<string> } {
  const services = [...new Set([...own, ...sent.main])].filter((s) => !sent.others.includes(s) && !sent.failed.includes(s))
  return { services, without: new Set(services.filter((s) => !sent.main.includes(s))) }
}

/** The one state its card shows, the worst first. */
export function trackerState(c: Facts, standing: TrackerStanding | undefined, now = Date.now()): TrackerState {
  const busy = backsOff(c, now)
  // A tracker that refuses calls can't be asked whether the sign-in still holds.
  if (!c.connected && !busy) return { kind: c.oAuth ? 'signed-out' : 'refused' }
  if (!c.syncReading) return { kind: 'off' }
  if (standing && standing.failed > 0) return { kind: 'failed', count: standing.failed }
  if (standing && standing.notFound > 0) return { kind: 'not-found', count: standing.notFound }
  if (busy) return { kind: 'busy', until: c.backOffUntil! }
  if (!standing) return { kind: 'pending' }
  if (standing.toSend > 0) return { kind: 'to-send', count: standing.toSend }
  return { kind: standing.total === 0 ? 'nothing' : 'in-step' }
}
