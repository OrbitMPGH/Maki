import type { MessageDescriptor } from '@lingui/core'
import { msg } from '@lingui/core/macro'
import { useApiQuery } from './apiHelpers'
import type { RecommendationItem } from './hooks'

/** The server's names, seen from the series the page is about. */
export type StoryRelation = 'Prequel' | 'Sequel' | 'Main story' | 'Side story' | 'Spin-off'

export const STORY_RELATIONS: Record<StoryRelation, MessageDescriptor> = {
  Prequel: msg`Prequel`,
  Sequel: msg`Sequel`,
  'Main story': msg`Main story`,
  'Side story': msg`Side story`,
  'Spin-off': msg`Spin-off`,
}

export interface SeriesStoryItem {
  /** The place in the row, from 1. */
  order: number
  relation: StoryRelation
  /** The series the page is about; its relation is its own part in the story. */
  here: boolean
  owned: boolean
  /** Owned only: the library series, its title and cover, and the chapters read out of those to read. */
  seriesId?: number
  title?: string
  coverUrl?: string
  read?: number
  readable?: number
  /** Not owned only. */
  item?: RecommendationItem
}

export interface SeriesStory {
  /** With a prequel, a sequel or a main story, so there is an order to read in. */
  whole: boolean
  /** In reading order, the series itself among them. Empty when nothing is linked to it. */
  items: SeriesStoryItem[]
}

export const seriesStoryKey = (seriesId: number) => ['series-story', seriesId]

/** The works MangaBaka links to this series. The series page's bundle brings it along. */
export function useSeriesStory(seriesId: number, enabled = true) {
  return useApiQuery<SeriesStory>(seriesStoryKey(seriesId), `/series/${seriesId}/story`, { enabled })
}
