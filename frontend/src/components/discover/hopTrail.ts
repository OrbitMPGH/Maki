import type { RecommendationItem } from '../../api/hooks'
import type { HopLens } from '../../api/rabbitHole'
import { OTHER_SOURCE, WHERE_NEXT_SOURCE, type ShortlistSource } from '../../api/shortlist'

export interface TrailStop {
  item: RecommendationItem; lens: HopLens | null; from: string | null; author?: string | null; origin?: boolean; source?: ShortlistSource;
}

export function stopSource(stop: TrailStop): ShortlistSource { return stop.source ?? (stop.lens ? WHERE_NEXT_SOURCE : OTHER_SOURCE) }
export interface Trail { stops: TrailStop[]; at: number; seen: TrailStop[] }
const idOf = (stop: TrailStop) => stop.item.providerId

export function startTrail(item: RecommendationItem, origin?: RecommendationItem | null, source?: ShortlistSource): Trail {
  const opened: TrailStop = { item, lens: null, from: null, source }
  return origin ? { stops: [{ item: origin, lens: null, from: null, origin: true }, opened], at: 1, seen: [] } : { stops: [opened], at: 0, seen: [] }
}

export function firstStop(trail: Trail): number { return trail.stops[0]?.origin ? 1 : 0 }

export function hop(trail: Trail, stop: TrailStop): Trail {
  const existing = trail.stops.findIndex((s) => idOf(s) === idOf(stop))
  if (existing >= 0) return existing >= firstStop(trail) ? { ...trail, at: existing } : trail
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

export function startOver(trail: Trail): Trail { const first = firstStop(trail); return { stops: trail.stops.slice(0, first + 1), at: first, seen: [] } }

export function visitedIds(trail: Trail): string[] {
  const shown = trail.stops[trail.at] ? idOf(trail.stops[trail.at]) : null
  return [...new Set([...trail.stops, ...trail.seen].map(idOf))].filter((id) => id !== shown)
}

export function seenCount(trail: Trail): number { return trail.stops.length - firstStop(trail) + trail.seen.length }
export type StripSlot = { stop: number } | { hidden: number }

export function stripStops(trail: Trail, max = 7): StripSlot[] {
  const total = trail.stops.length
  if (total <= max) return trail.stops.map((_, stop) => ({ stop }))
  const tail = max - 2
  let from = Math.max(1, total - tail)
  if (trail.at < from && trail.at > 0) from = Math.max(1, trail.at - Math.floor(tail / 2))
  const to = Math.min(total, from + tail)
  const slots: StripSlot[] = [{ stop: 0 }]
  if (from > 1) slots.push({ hidden: from - 1 })
  for (let stop = from; stop < to; stop++) slots.push({ stop })
  if (to < total) slots.push({ hidden: total - to })
  return slots
}
