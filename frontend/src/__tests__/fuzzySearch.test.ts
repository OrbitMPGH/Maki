import { describe, expect, it } from 'vitest'
import { exactTitlesFirst, fuzzyFilter, titleIndex } from '../lib/fuzzySearch'

const series = [
  { id: 1, titles: ['One Piece', 'ワンピース'] },
  { id: 2, titles: ['One Punch-Man'] },
  { id: 3, titles: ['Solo Leveling', 'Na Honjaman Level-up'] },
  { id: 4, titles: ['The Beginning After the End'] },
]
const titlesOf = titleIndex(series, (s) => s.titles)
const ids = (query: string) => fuzzyFilter(series, query, titlesOf).map((s) => s.id)

describe('exactTitlesFirst', () => {
  it('puts a title typed in full ahead of longer ones, under any of its names', () => {
    const rows = [
      { id: 1, titles: ['Blood Monster'] },
      { id: 2, titles: ['Monster Musume'] },
      { id: 3, titles: ['Monster', 'モンスター'] },
    ]
    const titles = titleIndex(rows, (r) => r.titles)
    expect(exactTitlesFirst(rows, 'monster', titles).map((r) => r.id)).toEqual([3, 1, 2])
    expect(exactTitlesFirst(rows, 'モンスター', titles).map((r) => r.id)).toEqual([3, 1, 2])
    expect(exactTitlesFirst(rows, 'mon', titles).map((r) => r.id)).toEqual([1, 2, 3])
  })
})

describe('fuzzyFilter', () => {
  it('keeps every item for an empty query', () => {
    expect(ids('  ')).toEqual([1, 2, 3, 4])
  })

  it('matches plainly by substring, word prefix or any title of an item', () => {
    expect(ids('one p')).toEqual([1, 2])
    expect(ids('level')).toEqual([3])
    expect(ids('honjaman')).toEqual([3])
    expect(ids('ワンピ')).toEqual([1])
  })

  it('shows typo matches only when nothing matches plainly', () => {
    expect(ids('onepeice')).toEqual([1])
    expect(ids('begining')).toEqual([4])
    // Two titles match plainly, so no typo match joins them.
    expect(ids('one')).toEqual([1, 2])
  })

  it('finds nothing for a word no title is close to', () => {
    expect(ids('zzqxwvy')).toEqual([])
  })
})
