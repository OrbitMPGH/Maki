import { i18n } from '@lingui/core'
import { beforeEach, expect, it } from 'vitest'
import type { WeeklyReason } from '../../api/discoverWeekly'
import type { RecommendationItem } from '../../api/hooks'
import { whyParts } from './whyParts'

beforeEach(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

const item = (fields: Partial<RecommendationItem> = {}) =>
  ({
    providerId: '5',
    title: 'A pick',
    matchedGenres: ['Drama', 'Mystery'],
    matchedTags: [],
    authorMatch: false,
    relationKind: null,
    relatedToTitle: null,
    becauseOfTitle: null,
    ...fields,
  }) as RecommendationItem
const weekly = (fields: Partial<WeeklyReason>): WeeklyReason => ({ key: 'feel', term: null, title: null, titleId: null, ...fields })
const names = (parts: ReturnType<typeof whyParts>) => parts?.shared.map((s) => s.name)

it('says nothing for a title the recommender did not choose', () => {
  // What a catalogue or search card carries: its own genres, and nothing about the reader.
  expect(whyParts(item())).toBeNull()
})

it('names the series, what it shares and the readers, in that order of the card', () => {
  const why = whyParts(
    item({
      becauseOfTitle: 'Iron Petal Academy',
      becauseOfId: '7',
      matchedTags: ['Found Family', 'Drama', 'Travel'],
      coRecommended: true,
    }),
  )
  expect(why?.series).toMatchObject([{ text: 'Feels like Iron Petal Academy', id: '7' }])
  // Tags first, a genre of the same name once, four at most.
  expect(names(why)).toEqual(['Found Family', 'Drama', 'Travel', 'Mystery'])
  expect(why?.shared.map((s) => s.genre)).toEqual([false, false, false, true])
  expect(why?.readers).toMatchObject({ text: 'Similar readers recommend it' })
})

it('has each series once, and says the crowd once', () => {
  const why = whyParts(
    item({
      relationKind: 'sequel',
      relatedToTitle: 'Iron Petal Academy',
      relatedToId: '7',
      becauseOfTitle: 'Iron Petal Academy',
      becauseOfId: '7',
      coRead: true,
      coReadWithTitle: 'Lanterns',
      coReadWithId: '8',
    }),
  )
  expect(why?.series.map((s) => s.id)).toEqual(['7', '8'])
  expect(why?.readers).toBeNull()
})

it('says what similar readers did, without a number', () => {
  const text = (fields: Partial<RecommendationItem>) => whyParts(item({ matchedTags: ['Travel'], ...fields }))?.readers?.text
  expect(text({ coRead: true })).toBe('Similar readers finished it')
  expect(text({ coRead: true, coRecommended: true })).toBe('Similar readers finished and recommend it')
  expect(text({ tasteMatch: true })).toBe('Close to your taste')
})

it('stays away when it would only say the line above the title again', () => {
  const bare = { matchedGenres: [], matchedTags: [] }
  expect(whyParts(item({ ...bare, becauseOfTitle: 'Iron Petal Academy' }))).toBeNull()
  expect(whyParts(item({ ...bare, coRecommended: true }))).toBeNull()
  // With an id there is a cover to press and how far the reader is in it.
  expect(whyParts(item({ ...bare, becauseOfTitle: 'Iron Petal Academy', becauseOfId: '7' }))).not.toBeNull()
})

it("gives a weekly pick the week's reason, and none of its own genres", () => {
  const why = whyParts(item(), weekly({ title: 'Lanterns', titleId: '8' }))
  expect(why).toMatchObject({ series: [{ text: 'Feels like Lanterns', id: '8' }], shared: [], readers: null })
  expect(whyParts(item(), weekly({ key: 'coread', title: 'Lanterns', titleId: '8' }))?.series[0].text).toBe(
    'Readers who finished Lanterns finished this too',
  )
  expect(names(whyParts(item(), weekly({ key: 'theme', term: 'Found Family' })))).toEqual(['Found Family'])
  expect(whyParts(item(), weekly({ key: 'readers' }))?.readers?.text).toBe('Read by people with a shelf like yours')
})

it('has no panel for a weekly pick without a reason of its own', () => {
  expect(whyParts(item(), weekly({ key: 'shelf' }))).toBeNull()
})
