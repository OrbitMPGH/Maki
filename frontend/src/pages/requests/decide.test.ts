import { describe, expect, it } from 'vitest'
import type { SeriesRequest } from '../../api/requests'
import { byAnswered, decideList, tabOf, yesKind, type Answer } from './decide'

const NOW = Date.parse('2026-12-30T12:00:00Z')

const request = (id: number, over: Partial<SeriesRequest> = {}) =>
  ({
    id,
    kind: 'NewSeries',
    status: 'Pending',
    seriesId: null,
    created: `2026-12-0${id}T00:00:00Z`,
    returnsAt: null,
    resolvedAt: null,
    chapterCount: null,
    have: null,
    wanted: null,
    waiting: null,
    people: [{ id: 2, name: 'Rin', note: null, created: '' }],
    ...over,
  }) as SeriesRequest

describe('tabOf', () => {
  it('takes a request kept for later off the list until its date', () => {
    expect(tabOf(request(1, { returnsAt: '2027-01-30T12:00:00Z' }), NOW)).toBe('done')
    expect(tabOf(request(1, { returnsAt: '2026-12-30T11:59:00Z' }), NOW)).toBe('decide')
  })

  it('keeps an approved one on its way until everything in the range is here', () => {
    const approved = (over: Partial<SeriesRequest>) => tabOf(request(1, { status: 'Approved', seriesId: 9, ...over }), NOW)
    expect(approved({ have: 58, wanted: 220 })).toBe('way')
    expect(approved({ have: 220, wanted: 220 })).toBe('done')
    // Queued on request though the series' settings don't want them.
    expect(approved({ kind: 'Chapters', have: 0, wanted: 0, waiting: 5 })).toBe('way')
    // Added, and no source has listed a chapter.
    expect(approved({ have: 0, wanted: 0, waiting: 0 })).toBe('way')
    expect(approved({ kind: 'Chapters', have: 0, wanted: 0, waiting: 0 })).toBe('done')
    expect(approved({ seriesId: null })).toBe('done')
  })
})

describe('decideList', () => {
  const ids = (list: SeriesRequest[]) => list.map((r) => r.id)

  it('puts what more people ask for first, then the newest, and a returned one by its return', () => {
    const two = [2, 3].map((id) => ({ id, name: '', note: null, created: '' }))
    const list = [request(1, { people: two }), request(2, { returnsAt: '2026-12-29T00:00:00Z' }), request(3), request(4)]
    expect(ids(decideList(list, new Map(), new Set(), NOW))).toEqual([1, 2, 4, 3])
  })

  it('leaves an answered one in its place, and one still being answered on the list', () => {
    const before = [request(3), request(2), request(1)]
    const after = [request(3), request(2, { status: 'Approved' }), request(1, { status: 'Approved' })]
    const answer: Answer = { request: before[1], kind: 'yes', result: after[1] }
    expect(ids(decideList(after, new Map([[2, answer]]), new Set([1]), NOW))).toEqual([3, 2, 1])
    expect(ids(decideList(after, new Map(), new Set(), NOW))).toEqual([3])
  })
})

it('lists what comes back before the answers, the next one first', () => {
  const list = [
    request(1, { status: 'Rejected', resolvedAt: '2026-12-01T00:00:00Z' }),
    request(2, { status: 'Approved', resolvedAt: '2026-12-05T00:00:00Z' }),
    request(3, { returnsAt: '2027-01-20T00:00:00Z' }),
    request(4, { returnsAt: '2027-01-10T00:00:00Z' }),
  ]
  expect(list.sort(byAnswered).map((r) => r.id)).toEqual([4, 3, 2, 1])
})

it('says what a yes does', () => {
  expect(yesKind(request(1), undefined, true)).toEqual({ kind: 'addAndDownload' })
  expect(yesKind(request(1, { chapterCount: 0 }), undefined, true)).toEqual({ kind: 'add' })
  expect(yesKind(request(1), undefined, false)).toEqual({ kind: 'add' })
  // An approval that was cut short after the series was added.
  expect(yesKind(request(1, { seriesId: 9 }), 18, true)).toEqual({ kind: 'download', count: 18 })
  expect(yesKind(request(1, { kind: 'Chapters', seriesId: 9 }), 0, true)).toEqual({ kind: 'approve' })
  expect(yesKind(request(1, { kind: 'Chapters', seriesId: 9 }), undefined, true)).toEqual({ kind: 'download', count: null })
})
