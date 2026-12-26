import { describe, expect, it } from 'vitest'
import type { ChapterDto } from '../../api/types'
import type { AnimeSpan } from '../../lib/animeCoverage'
import type { RenderedRow } from './ChapterTableBody'
import { offeredFilters } from './chapterTable'
import { openingChapter, openPage, placeOfChapter } from './nextChapterRow'

const chapter = (id: number) => ({ id, number: id }) as ChapterDto
const row = (id: number): RenderedRow => ({ kind: 'chapter', key: `chapter:${id}`, chapter: chapter(id) })
const volume = (collapsed: boolean, ...ids: number[]): RenderedRow => ({
  kind: 'volume',
  key: `volume:${ids[0]}`,
  collapsed,
  group: { key: `v${ids[0]}`, volume: ids[0], chapters: ids.map(chapter) },
})
const season = (...ids: number[]): RenderedRow => ({
  kind: 'span',
  key: `span:${ids[0]}`,
  span: {} as AnimeSpan,
  rows: ids.map(chapter),
})

const pages = [[row(1), row(2)], [row(3), row(4)], [season(5, 6), volume(true, 7, 8)]]
const reading = { next: 4 as number | null, started: true, named: false, restored: false }
const opens = (from: Partial<typeof reading>, chosen: number | null = null) =>
  openPage(chosen, pages, openingChapter({ ...reading, ...from }))

describe('where the chapter table opens', () => {
  it('opens on the page with the next chapter', () => {
    expect(opens({})).toBe(2)
  })

  it('counts a folded season and a collapsed volume as holding their chapters', () => {
    expect(placeOfChapter(pages, 6)).toEqual({ page: 3, index: 0 })
    expect(placeOfChapter(pages, 8)).toEqual({ page: 3, index: 1 })
  })

  it('finds the row of an open volume rather than its heading', () => {
    expect(placeOfChapter([[volume(false, 1, 2), row(1), row(2)]], 2)).toEqual({ page: 1, index: 2 })
  })

  it.each<[string, Partial<typeof reading>]>([
    ['nothing is read', { started: false }],
    ['the series is read to the end', { next: null }],
    ['the filter hides the chapter', { next: 99 }],
    ['the page leads to a chapter of its own', { named: true }],
    ['Back brings a scroll place', { restored: true }],
  ])('opens at the start when %s', (_, from) => {
    expect(opens(from)).toBe(1)
  })

  it('leaves the page the reader is on', () => {
    expect(opens({}, 1)).toBe(1)
    expect(opens({}, 3)).toBe(3)
  })
})

describe('the chapter filters offered', () => {
  const filters = [{ value: 'wanted', count: 3 }, { value: 'specials', count: 0 }, { value: 'unread' }]
  const names = (inUse: string) => offeredFilters(filters, inUse).map((f) => f.value)

  it('leaves out one with nothing in it', () => {
    expect(names('all')).toEqual(['wanted', 'unread'])
  })

  it('keeps an empty one while it is in use', () => {
    expect(names('specials')).toEqual(['wanted', 'specials', 'unread'])
  })
})
