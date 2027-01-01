import { describe, expect, it } from 'vitest'
import { prepareQuery, prepareTitle } from '../../lib/fuzzySearch'
import { actionFit, best, FIT, hasGoodMatch, mergeRanked, nameFit, rankSeries, type RankedSeries } from './rank'

const series = (id: number, displayTitle: string, more: Partial<RankedSeries> & { also?: string[] } = {}) => ({
  id, displayTitle, archivedAt: null, lastReadAt: null, also: [] as string[], ...more,
})
type Item = ReturnType<typeof series>
const titlesOf = (s: Item) => [s.displayTitle, ...s.also].map(prepareTitle)
const names = (list: Item[], text: string) => rankSeries(list, text, titlesOf).map((f) => f.item.displayTitle)
const fit = (typed: string, name: string) => nameFit(prepareQuery(typed), prepareTitle(name))

describe('nameFit', () => {
  it('knows the name, its start, a word that starts so, and a part of it', () => {
    expect(fit('library', 'Library')).toBe(FIT.exact)
    expect(fit('spy family', 'SPY×FAMILY')).toBe(FIT.exact)
    expect(fit('re', 'Requests')).toBe(FIT.starts)
    expect(fit('re', 'The Return of the Hero')).toBe(FIT.starts)
    expect(fit('ret her', 'The Return of the Hero')).toBe(FIT.starts)
    expect(fit('re', 'Dark reader mode')).toBe(FIT.starts)
    expect(fit('eturn', 'The Return')).toBe(FIT.contains)
    expect(fit('re', 'Library')).toBeNull()
    expect(fit('', 'Library')).toBeNull()
  })
})

describe('rankSeries', () => {
  it('puts those you read first, the latest first, before the ones that only contain it', () => {
    const list = [
      series(1, 'Akira'),
      series(2, 'Reborn'),
      series(3, 'The Return', { lastReadAt: '2026-12-01T00:00:00Z' }),
      series(4, 'Real', { lastReadAt: '2026-12-20T00:00:00Z' }),
      series(5, 'Fire Force', { lastReadAt: '2026-12-28T00:00:00Z' }),
    ]
    expect(names(list, 're')).toEqual(['Real', 'The Return', 'Reborn', 'Fire Force'])
    expect(names([...list].reverse(), 're')).toEqual(['Real', 'The Return', 'Reborn', 'Fire Force'])
  })

  it('takes the best of a series\u2019 titles, and an exact one before a longer one read today', () => {
    const list = [
      series(1, 'Naruto Gaiden', { lastReadAt: '2026-12-28T00:00:00Z' }),
      series(2, 'Naruto'),
      series(3, 'Sousou no Frieren', { also: ['Frieren'] }),
    ]
    expect(names(list, 'naruto')).toEqual(['Naruto', 'Naruto Gaiden'])
    expect(rankSeries(list, 'frieren', titlesOf)[0]).toMatchObject({ fit: FIT.exact })
  })

  it('puts archived ones last among their equals', () => {
    const list = [
      series(1, 'Real', { archivedAt: '2026-01-01', lastReadAt: '2026-12-20T00:00:00Z' }),
      series(2, 'Reborn'),
      series(3, 'Fire Force'),
    ]
    expect(names(list, 're')).toEqual(['Reborn', 'Real', 'Fire Force'])
  })

  it('forgives a typo only when nothing fits, and that is no good match', () => {
    const list = [series(1, 'Frieren'), series(2, 'Akira')]
    const found = rankSeries(list, 'freiren', titlesOf)
    expect(found.map((f) => f.item.id)).toEqual([1])
    expect(hasGoodMatch(found)).toBe(false)
    expect(hasGoodMatch(rankSeries(list, 'fri', titlesOf))).toBe(true)
  })
})

describe('actionFit', () => {
  it('fits a phrase or the start of one, never the middle', () => {
    expect(actionFit('pause', 'Pause downloads', ['pause'])).toBe(FIT.exact)
    expect(actionFit('pau', 'Pause downloads', ['pause'])).toBe(FIT.starts)
    expect(actionFit('dark', 'Background', ['theme', 'dark'])).toBe(FIT.exact)
    expect(actionFit('ause', 'Pause downloads', ['pause'])).toBeNull()
  })
})

describe('mergeRanked', () => {
  it('has the exact names first, then series, pages and settings that start so, then the rest', () => {
    const row = (name: string, at: (typeof FIT)[keyof typeof FIT]) => ({ row: name, fit: at })
    expect(
      mergeRanked({
        series: [row('series starts', FIT.starts), row('series contains', FIT.contains)],
        page: [row('page', FIT.exact), row('page starts', FIT.starts)],
        setting: [row('setting starts', FIT.starts), row('setting by word', FIT.other)],
        action: [row('action', FIT.exact)],
      }),
    ).toEqual([
      'page', 'action', 'series starts', 'page starts', 'setting starts', 'series contains', 'setting by word',
    ])
  })

  it('has a series one typo away only where nothing has the word itself', () => {
    const series = [{ row: 'typo', fit: FIT.other }]
    const setting = [{ row: 'setting by word', fit: FIT.other }]
    expect(mergeRanked({ series, setting, page: [], action: [] })).toEqual(['setting by word', 'typo'])
    expect(mergeRanked({ series, setting, page: [{ row: 'page', fit: FIT.exact }], action: [] })).toEqual([
      'page', 'setting by word',
    ])
  })

  it('cuts each kind after its best', () => {
    expect(best([{ fit: FIT.other }, { fit: FIT.exact }, { fit: FIT.starts }], 2)).toEqual([
      { fit: FIT.exact }, { fit: FIT.starts },
    ])
  })
})
