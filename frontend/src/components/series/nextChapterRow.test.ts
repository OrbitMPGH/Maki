import { describe, expect, it } from 'vitest'
import type { ChapterDto } from '../../api/types'
import type { AnimeSpan } from '../../lib/animeCoverage'
import type { RenderedRow } from './ChapterTableBody'
import { offeredFilters } from './chapterTable'
import { openingChapter, rowOfChapter } from './nextChapterRow'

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

const rows = [row(1), row(2), row(3), row(4), season(5, 6), volume(true, 7, 8)]
const reading = { next: 4 as number | null, started: true, named: false, restored: false }
const opens = (from: Partial<typeof reading>) => rowOfChapter(rows, openingChapter({ ...reading, ...from }))

describe('where the chapter table opens', () => {
  it('opens at the next chapter', () => {
    expect(opens({})).toBe(3)
  })

  it('counts a folded season and a closed volume as holding their chapters', () => {
    expect(rowOfChapter(rows, 6)).toBe(4)
    expect(rowOfChapter(rows, 8)).toBe(5)
  })

  it('finds the row of an open volume rather than its heading', () => {
    expect(rowOfChapter([volume(false, 1, 2), row(1), row(2)], 2)).toBe(2)
  })

  it.each<[string, Partial<typeof reading>]>([
    ['nothing is read', { started: false }],
    ['the series is read to the end', { next: null }],
    ['the filter hides the chapter', { next: 99 }],
    ['the page leads to a chapter of its own', { named: true }],
    ['Back brings a scroll place', { restored: true }],
  ])('opens at the start when %s', (_, from) => {
    expect(opens(from)).toBeNull()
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
