import type { RecommendationItem } from '../../api/hooks'
import type { HopLens } from '../../api/rabbitHole'

/** One series on the trail and how it was reached. */
export interface TrailStop {
  item: RecommendationItem
  /** The lane it was picked from; null for the series the modal opened on. */
  lens: HopLens | null
  /** Title of the stop it was picked from. */
  from: string | null
  /** The creator a "More by" pick is by. */
  author?: string | null
  /** The reader's own series the trail started from (opened from its series page). */
  origin?: boolean
}

/**
 * The hops of one modal session. `stops` is the current line from the first stop, `at` the one
 * shown; stops after `at` are where Forward goes. Picking something new from an earlier stop moves
 * the stops after it to `seen`, so nothing seen in the session is lost or offered again.
 */
export interface Trail {
  stops: TrailStop[]
  at: number
  seen: TrailStop[]
}

const idOf = (stop: TrailStop) => stop.item.providerId

export function startTrail(item: RecommendationItem, origin?: RecommendationItem | null): Trail {
  const opened: TrailStop = { item, lens: null, from: null }
  return origin
    ? { stops: [{ item: origin, lens: null, from: null, origin: true }, opened], at: 1, seen: [] }
    : { stops: [opened], at: 0, seen: [] }
}

/** Index of the stop the modal opened on: the origin series is before it, never shown in the modal. */
export function firstStop(trail: Trail): number {
  return trail.stops[0]?.origin ? 1 : 0
}

export function hop(trail: Trail, stop: TrailStop): Trail {
  const next = trail.stops[trail.at + 1]
  if (next && idOf(next) === idOf(stop)) return { ...trail, at: trail.at + 1 }
  const kept = trail.stops.slice(0, trail.at + 1)
  const dropped = trail.stops.slice(trail.at + 1)
  const stops = [...kept, stop]
  const onTrail = new Set(stops.map(idOf))
  const seen = [...trail.seen, ...dropped].filter((s, i, all) => !onTrail.has(idOf(s)) && all.findIndex((o) => idOf(o) === idOf(s)) === i)
  return { stops, at: stops.length - 1, seen }
}

export function goTo(trail: Trail, index: number): Trail {
  if (index < firstStop(trail) || index >= trail.stops.length) return trail
  return { ...trail, at: index }
}

/** Back to the stop the modal opened on, forgetting the rest. */
export function startOver(trail: Trail): Trail {
  const first = firstStop(trail)
  return { stops: trail.stops.slice(0, first + 1), at: first, seen: [] }
}

/** Every series seen in the session but the one shown, for the server to leave out. */
export function visitedIds(trail: Trail): string[] {
  const shown = trail.stops[trail.at] ? idOf(trail.stops[trail.at]) : null
  return [...new Set([...trail.stops, ...trail.seen].map(idOf))].filter((id) => id !== shown)
}

/** Stops counted as seen: the trail's own (without the origin) and the branches left behind. */
export function seenCount(trail: Trail): number {
  return trail.stops.length - firstStop(trail) + trail.seen.length
}

/**
 * Which stops the strip shows when the trail is long: the first, a `+N` for the hidden middle, and
 * the last few, always including the one shown. Null marks where the `+N` goes.
 */
export function stripStops(trail: Trail, max = 7): (number | null)[] {
  const all = trail.stops.map((_, i) => i)
  if (all.length <= max) return all
  const tail = max - 2
  let from = Math.max(1, all.length - tail)
  if (trail.at < from && trail.at > 0) from = Math.max(1, trail.at - Math.floor(tail / 2))
  const shown = all.slice(from, from + tail)
  return [0, null, ...shown, ...(shown[shown.length - 1] < all.length - 1 ? [null] : [])]
}
