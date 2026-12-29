import { t as now } from '@lingui/core/macro'
import type { WeeklyReason } from '../../api/discoverWeekly'
import type { RecommendationItem } from '../../api/hooks'
import { IconAffiliate, IconHeartFilled, IconIntersect, IconUsers, type Icon } from '../../lib/icons'
import { coReadPhrase, engineReason, relationPhrase } from '../ui/DiscoverRail'
import { weeklyReasonText } from './weeklyReason'

/** A series of the reader's that a pick is close to. */
export interface WhySeries {
  Glyph: Icon
  text: string
  title: string
  /** Its MangaBaka id, when the reason came with one. */
  id: string | null
  /** The catalogue's cover, for one the library doesn't have. */
  thumb: string | null
}

export interface WhyParts {
  series: WhySeries[]
  /** What it shares with the reader's series, tags before genres. */
  shared: { name: string; genre: boolean }[]
  readers: { Glyph: Icon; text: string; note?: string } | null
}

const SHARED_MAX = 4

function closeTo(item: RecommendationItem, weekly: WeeklyReason | null): WhySeries[] {
  const found: WhySeries[] = []
  const add = (entry: WhySeries) => {
    if (!found.some((s) => (s.id && entry.id ? s.id === entry.id : s.title === entry.title))) found.push(entry)
  }
  if (weekly?.title) {
    add({
      Glyph: weekly.key === 'feel' || weekly.key === 'theme' ? IconIntersect : IconUsers,
      text: weeklyReasonText(weekly),
      title: weekly.title,
      id: weekly.titleId,
      thumb: null,
    })
  }
  if (item.relationKind && item.relatedToTitle) {
    add({
      Glyph: IconAffiliate,
      text: relationPhrase(item.relationKind, item.relatedToTitle),
      title: item.relatedToTitle,
      id: item.relatedToId ?? null,
      thumb: item.relatedToThumbUrl ?? null,
    })
  }
  if (item.becauseOfTitle) {
    const { becauseOfTitle } = item
    add({
      Glyph: IconIntersect,
      text: now`Feels like ${becauseOfTitle}`,
      title: becauseOfTitle,
      id: item.becauseOfId ?? null,
      thumb: item.becauseOfThumbUrl ?? null,
    })
  }
  if (item.coRead && item.coReadWithTitle) {
    add({
      Glyph: IconUsers,
      text: coReadPhrase(item),
      title: item.coReadWithTitle,
      id: item.coReadWithId ?? null,
      thumb: item.coReadWithThumbUrl ?? null,
    })
  }
  return found
}

function similarReaders(item: RecommendationItem, weekly: WeeklyReason | null, series: WhySeries[]): WhyParts['readers'] {
  // Said already when the crowd's reason names a series above.
  const finished = item.coRead === true && !series.some((s) => s.Glyph === IconUsers)
  if (finished || item.coRecommended) {
    return {
      Glyph: IconUsers,
      text: !finished
        ? now`Similar readers recommend it`
        : item.coRecommended
          ? now`Similar readers finished and recommend it`
          : now`Similar readers finished it`,
      note: now`Readers whose lists overlap with yours.`,
    }
  }
  if (weekly?.key === 'readers' && !weekly.title) return { Glyph: IconUsers, text: weeklyReasonText(weekly) }
  return item.tasteMatch ? { Glyph: IconHeartFilled, text: now`Close to your taste` } : null
}

/**
 * What the "Why this pick" panel can say about a title, from its card alone. Null when nothing but the
 * line above the title is known, and for a title the recommender didn't choose: its genres are only its
 * genres, not something it shares with the reader.
 */
export function whyParts(item: RecommendationItem, weekly: WeeklyReason | null = null): WhyParts | null {
  const line = engineReason(item)
  if (!line && !weekly) return null
  const series = closeTo(item, weekly)
  const shared: WhyParts['shared'] = []
  if (line) {
    for (const name of item.matchedTags) shared.push({ name, genre: false })
    for (const name of item.matchedGenres) if (!item.matchedTags.includes(name)) shared.push({ name, genre: true })
  }
  if (weekly?.key === 'theme' && weekly.term && !weekly.title) shared.unshift({ name: weekly.term, genre: false })
  const readers = similarReaders(item, weekly, series)
  if (series.length === 0 && shared.length === 0) {
    // Alone, this is the line above the title once more. Discover Weekly's picks have no such line.
    return readers && !line ? { series, shared, readers } : null
  }
  if (line && shared.length === 0 && !readers && series.length === 1 && !series[0].id) return null
  return { series, shared: shared.slice(0, SHARED_MAX), readers }
}
