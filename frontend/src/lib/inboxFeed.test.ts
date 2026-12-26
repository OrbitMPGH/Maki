import { describe, expect, it } from 'vitest'
import type { InboxItem } from '../api/inbox'
import { bellViewOf, firstToRead, foldInbox, isFold, looseTail } from './inboxFeed'

const at = (day: number, hour = 12) => new Date(2026, 11, day, hour).toISOString()

const row = (id: number, patch: Partial<InboxItem> = {}): InboxItem => ({
  id,
  type: 'seriesStatusChanged',
  level: 'info',
  title: '',
  body: '',
  seriesId: id,
  chapterId: null,
  url: null,
  coverUrl: null,
  createdAt: at(20),
  read: false,
  kind: 'status',
  ...patch,
})

/** Ids, with those of a fold in brackets. */
const shape = (items: InboxItem[]) =>
  foldInbox(items).map((entry) => (isFold(entry) ? entry.items.map((i) => i.id) : entry.id))

describe('foldInbox', () => {
  it('folds three in a row and leaves two alone', () => {
    expect(shape([row(3), row(2), row(1)])).toEqual([[3, 2, 1]])
    expect(shape([row(2), row(1)])).toEqual([2, 1])
  })

  it('stops at another kind, another day and a row without a kind', () => {
    expect(shape([row(5), row(4), row(3, { kind: 'upgrade' }), row(2), row(1)])).toEqual([5, 4, 3, 2, 1])
    expect(shape([row(5), row(4), row(3, { createdAt: at(19) }), row(2, { createdAt: at(19) })])).toEqual([5, 4, 3, 2])
    expect(shape([row(5), row(4), row(3), row(2, { kind: null }), row(1)])).toEqual([[5, 4, 3], 2, 1])
  })

  it('never folds rows without a kind', () => {
    expect(shape([row(3, { kind: null }), row(2, { kind: undefined }), row(1, { kind: null })])).toEqual([3, 2, 1])
  })

  it('keeps every row, in order', () => {
    const items = [row(6, { kind: null }), row(5), row(4), row(3), row(2, { kind: 'sources' }), row(1, { kind: 'sources' })]
    expect(foldInbox(items).flatMap((entry) => (isFold(entry) ? entry.items : [entry]))).toEqual(items)
  })
})

describe('looseTail', () => {
  it('names the rows the next page could close into a fold', () => {
    expect(looseTail([row(3, { kind: null }), row(2), row(1)]).map((i) => i.id)).toEqual([2, 1])
  })
  it('is empty after a fold, after a row of no kind, and for no rows', () => {
    expect(looseTail([row(3), row(2), row(1)])).toEqual([])
    expect(looseTail([row(2), row(1, { kind: null })])).toEqual([])
    expect(looseTail([])).toEqual([])
  })
})

it('fills Read on the first unread chapter only', () => {
  expect(firstToRead([row(4), row(3, { readChapterId: 9, read: true }), row(2, { readChapterId: 8 }), row(1, { readChapterId: 7 })])).toBe(2)
  expect(firstToRead([row(1, { readChapterId: 7, read: true })])).toBeNull()
})

describe('bellViewOf', () => {
  it('puts a chapter under To read, other series under Library, the system under Server', () => {
    expect(bellViewOf(row(1, { type: 'chapterDownloaded', readChapterId: 7 }), true)).toBe('to-read')
    expect(bellViewOf(row(1, { type: 'chapterDownloaded' }), true)).toBe('library')
    expect(bellViewOf(row(1, { type: 'backupFinished', seriesId: null }), true)).toBe('server')
    expect(bellViewOf(row(1, { type: 'levelUp', seriesId: null }), true)).toBeNull()
  })
  it('counts requests as Server only for someone who decides them', () => {
    expect(bellViewOf(row(1, { type: 'requestSubmitted' }), true)).toBe('server')
    expect(bellViewOf(row(1, { type: 'requestApproved' }), false)).toBe('library')
    expect(bellViewOf(row(1, { type: 'requestRejected', seriesId: null }), false)).toBeNull()
  })
})
