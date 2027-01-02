import { beforeAll, expect, it } from 'vitest'
import { i18n } from '@lingui/core'
import type { ChapterProgressDto } from '../../api/reader'
import type { ChapterDto } from '../../api/types'
import { chapterListItems, searchRows, type ChapterRow } from './chapterListRows'

beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

const chapter = (id: number, patch: Partial<ChapterDto> = {}): ChapterDto => ({
  id,
  seriesId: 1,
  number: id,
  numberRaw: null,
  volume: null,
  title: null,
  isOneShot: false,
  language: 'en',
  releaseDate: null,
  wanted: true,
  hasFile: true,
  fileRemovedAt: null,
  fileAutoRemoved: false,
  fileMissing: false,
  fileDeleteDueAt: null,
  delistedAt: null,
  editedAt: null,
  filePath: null,
  fileSourceName: null,
  fileReleaseName: null,
  fileVolume: null,
  fileQuality: null,
  ...patch,
})
const progress = (chapterId: number, patch: Partial<ChapterProgressDto> = {}): [number, ChapterProgressDto] => [
  chapterId,
  { chapterId, pageIndex: 0, pageCount: 20, completed: false, external: false, watched: false, unreadAt: null, updatedAt: '', ...patch },
]
const list = (chapters: ChapterDto[], options: Partial<Parameters<typeof chapterListItems>[1]> = {}) =>
  chapterListItems(chapters, { progress: new Map(), queue: new Map(), asked: new Set(), sort: 'asc', grouped: false, ...options })
const rows = (...args: Parameters<typeof list>) => list(...args) as ChapterRow[]
const numbers = (items: ReturnType<typeof list>) => items.map((item) => (item as ChapterRow).number)

it('tells every state apart', () => {
  const found = rows(
    [
      chapter(1),
      chapter(2),
      chapter(3),
      chapter(4, { hasFile: false }),
      chapter(5, { hasFile: false }),
      chapter(6, { hasFile: false, wanted: false }),
      chapter(7, { fileMissing: true }),
      chapter(8, { hasFile: false }),
      chapter(9, { hasFile: false }),
    ],
    {
      progress: new Map([progress(1, { completed: true }), progress(2, { pageIndex: 7 }), progress(5, { completed: true })]),
      queue: new Map([[4, 'active'], [8, 'failed']]),
      asked: new Set([8, 9]),
    },
  )
  expect(found.map((row) => row.state)).toEqual([
    'read', 'reading', 'unread', 'coming', 'missing', 'unwanted', 'lost', 'missing', 'coming',
  ])
  expect(found[1]).toMatchObject({ page: 8, pageCount: 20 })
  expect(found[4].read).toBe(true)
})

it('heads each volume in the order of the series page, and leaves the volume out of the rows', () => {
  const chapters = [chapter(1, { volume: 1 }), chapter(2, { volume: 1 }), chapter(3, { volume: 2 }), chapter(4)]
  const items = list(chapters, { grouped: true })
  expect(items.map((item) => (item.kind === 'volume' ? `v${item.volume}` : item.number))).toEqual(['v1', 1, 2, 'v2', 3, 'vnull', 4])
  expect((items[1] as ChapterRow).label).toBe('Ch. 1')
  expect(rows(chapters)[0].label).toBe('Vol. 1 Ch. 1')
  const newest = list(chapters, { grouped: true, sort: 'desc' })
  expect(newest.map((item) => (item.kind === 'volume' ? `v${item.volume}` : item.number))).toEqual(['v2', 3, 'v1', 2, 1, 'vnull', 4])
})

it('leaves release tags out of the titles', () => {
  expect(rows([chapter(1, { title: '(1r0n)' }), chapter(2, { title: 'The Lantern' })]).map((row) => row.title)).toEqual([null, 'The Lantern'])
})

it('finds the asked number first, then the numbers that hold it, then titles', () => {
  const items = list([chapter(5), chapter(54.5), chapter(154), chapter(540), chapter(54), chapter(600, { title: 'Room 54' })])
  expect(numbers(searchRows(items, '54'))).toEqual([54, 54.5, 154, 540, 600])
  expect(numbers(searchRows(items, 'Ch. 54'))).toEqual([54, 54.5, 154, 540])
  expect(numbers(searchRows(items, '54.'))).toEqual([54, 54.5])
})

it('finds titles whatever their accents, and drops the headings', () => {
  const items = list([chapter(1, { volume: 1, title: 'Café at Dusk' }), chapter(2, { volume: 1 })], { grouped: true })
  expect(numbers(searchRows(items, 'cafe'))).toEqual([1])
  expect(searchRows(items, '')).toHaveLength(3)
  expect(searchRows(items, 'nothing')).toEqual([])
})

it('leaves out titles that only repeat the number', () => {
  const titles = ['Chapter 54', 'Ch. 054', '54', '第54話', 'Chapter 55', 'Room 54', 'Chapter 54: Rain']
  expect(rows(titles.map((title, i) => chapter(i, { number: 54, title }))).map((row) => row.title)).toEqual([
    null, null, null, null, 'Chapter 55', 'Room 54', 'Chapter 54: Rain',
  ])
})
