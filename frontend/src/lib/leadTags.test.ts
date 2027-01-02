import { describe, expect, it } from 'vitest'
import { recommendationStub, type RecommendationItem } from '../api/hooks'
import { isDark, leadTags, type LeadMemory } from './leadTags'

const item = (id: string, tags: string[], extra: Partial<RecommendationItem> = {}): RecommendationItem => ({
  ...recommendationStub(id),
  matchedTags: tags,
  ...extra,
})
const words = (items: RecommendationItem[], { leads }: LeadMemory) => items.map((i) => leads.get(i.providerId)?.name ?? null)

describe('leadTags', () => {
  it('leads with the rarest tag of the list', () => {
    const items = [item('1', ['Isekai', 'Body Horror']), item('2', ['Isekai']), item('3', ['Isekai', 'Slapstick'])]
    expect(words(items, leadTags(items))).toEqual(['Body Horror', 'Isekai', 'Slapstick'])
  })

  it('keeps the order of the server among tags that are equally rare', () => {
    const items = [item('1', ['Revenge', 'Isekai'])]
    expect(words(items, leadTags(items))).toEqual(['Revenge'])
  })

  it('never says the same on two cards next to each other', () => {
    const items = ['1', '2', '3', '4'].map((id) => item(id, ['Found Family']))
    expect(words(items, leadTags(items))).toEqual(['Found Family', null, 'Found Family', null])
    const both = ['1', '2', '3', '4', '5', '6'].map((id) => item(id, ['Found Family', 'Teamwork', 'Philosophy']))
    const said = words(both, leadTags(both))
    said.forEach((word, index) => expect([said[index + 1], said[index + 2]]).not.toContain(word))
  })

  it('takes a genre where there is no tag, or where the neighbour has the only one', () => {
    const items = [
      item('1', ['Isekai'], { matchedGenres: ['Action'] }),
      item('2', ['Isekai'], { matchedGenres: ['Action'] }),
      item('3', [], { matchedGenres: ['Drama'] }),
      item('4', []),
    ]
    const { leads } = leadTags(items)
    expect([...leads.values()]).toEqual([
      { kind: 'tag', name: 'Isekai' },
      { kind: 'genre', name: 'Action' },
      { kind: 'genre', name: 'Drama' },
      null,
    ])
  })

  it('never leads with a dark theme', () => {
    const items = [
      item('1', ['Suicide', 'Coming of Age']),
      item('2', ['Cannibalism', 'Dead Parents'], { matchedGenres: ['Mystery'] }),
      item('3', ['Terrorism'], { coRead: true }),
    ]
    expect(words(items, leadTags(items))).toEqual(['Coming of Age', 'Mystery', null])
  })

  it('tells a dark theme from a word that only sounds like one', () => {
    const dark = ['Death of Loved One', 'Domestic Abuse', 'Violence', 'Mass Murder', 'Sex Slave', 'Bullying', 'Ero Guro', 'Terminal Illness', 'Traumatic Past']
    const fine = ['Undead', 'Necromancer', 'Death Game', 'Murder Mystery', 'Deadline', 'Haraguro Male Lead', 'Body Horror', 'Revenge', 'Loneliness', 'Skills']
    expect(dark.filter((tag) => !isDark(tag))).toEqual([])
    expect(fine.filter(isDark)).toEqual([])
  })

  it('leaves the first place to a reason that names a series or an author', () => {
    const tags = ['Revenge']
    const items = [
      item('1', tags, { becauseOfTitle: 'Haikyu!!' }),
      item('2', tags, { relationKind: 'Sequel', relatedToTitle: 'Real' }),
      item('3', tags, { authorMatch: true }),
      item('4', tags, { coRead: true, coReadWithTitle: 'Real' }),
      item('5', tags, { coRead: true }),
    ]
    expect(words(items, leadTags(items))).toEqual([null, null, null, null, 'Revenge'])
  })

  const TAGS = ['Isekai', 'Revenge', 'Teamwork', 'Travel', 'Philosophy']
  const list = Array.from({ length: 12 }, (_, i) => item(String(i), [TAGS[i % 5], TAGS[(i * 2) % 5], TAGS[(i + 3) % 5]]))

  it('changes no words when more is loaded', () => {
    const first = leadTags(list.slice(0, 6))
    expect(words(list.slice(0, 6), leadTags(list, first))).toEqual(words(list.slice(0, 6), first))
  })

  it('changes no words when a card goes or comes back, and its neighbours still differ', () => {
    const all = leadTags(list)
    for (let gone = 0; gone < list.length; gone++) {
      const left = list.filter((_, i) => i !== gone)
      const after = leadTags(left, all)
      const said = words(left, after)
      expect(said).toEqual(words(left, all))
      said.forEach((word, i) => word && expect(said[i + 1]).not.toBe(word))
      expect(words(list, leadTags(list, after))).toEqual(words(list, all))
    }
  })

  it('starts over for another order and for another list', () => {
    const turned = [...list].reverse()
    expect(words(turned, leadTags(turned, leadTags(list)))).toEqual(words(turned, leadTags(turned)))
    const few = list.filter((_, i) => i % 3 === 0)
    expect(words(few, leadTags(few, leadTags(list)))).toEqual(words(few, leadTags(few)))
  })

  it('gives the same answer when asked twice', () => {
    const once = leadTags(list)
    expect(words(list, leadTags(list, once))).toEqual(words(list, once))
  })
})
