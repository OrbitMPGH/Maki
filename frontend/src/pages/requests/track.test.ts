import { describe, expect, it } from 'vitest'
import type { SeriesRequest } from '../../api/requests'
import { canAskAgain, goalOf, inOrder, stageOf } from './track'

const NOW = Date.parse('2026-12-30T12:00:00Z')

const request = (over: Partial<SeriesRequest>): SeriesRequest => ({
  id: 1,
  kind: 'NewSeries',
  status: 'Pending',
  userId: 2,
  requestedBy: 'Rin',
  metadataProviderId: '10',
  seriesId: null,
  title: 'Starlit Ferry',
  coverUrl: null,
  year: null,
  chapterStart: null,
  chapterEnd: null,
  note: null,
  created: '2026-12-20T00:00:00Z',
  resolvedAt: null,
  resolvedBy: null,
  resolutionNote: null,
  queuedCount: null,
  editedAt: null,
  editedBy: null,
  originalChapterStart: null,
  originalChapterEnd: null,
  returnsAt: null,
  type: null,
  synopsis: null,
  publicationStatus: null,
  chapterCount: null,
  contentRating: null,
  have: null,
  wanted: null,
  waiting: null,
  firstChapterId: null,
  firstChapterNumber: null,
  newer: 0,
  people: [],
  others: 0,
  mine: true,
  ...over,
})

const approved = (over: Partial<SeriesRequest>) => request({ status: 'Approved', seriesId: 5, ...over })

describe('stageOf', () => {
  it.each([
    ['waiting', request({})],
    ['later', request({ returnsAt: '2027-01-20T00:00:00Z' })],
    ['waiting', request({ returnsAt: '2026-12-29T00:00:00Z' })],
    ['approving', request({ status: 'Processing' })],
    ['refused', request({ status: 'Rejected' })],
    ['gone', approved({ seriesId: null })],
    ['hidden', approved({ seriesId: null, hidden: true })],
    ['coming', approved({ kind: 'Chapters', have: 1, wanted: 3, waiting: 2 })],
    ['coming', approved({ have: 0, wanted: 0 })],
    ['coming', approved({ have: 58, wanted: 220 })],
    ['ready', approved({ have: 220, wanted: 220 })],
  ] as const)('is %s', (stage, r) => {
    expect(stageOf(r, NOW)).toBe(stage)
  })

  it('stays ready when an ongoing series gets a new chapter', () => {
    const r = approved({ have: 220, wanted: 221, newer: 1 })
    expect(goalOf(r)).toBe(220)
    expect(stageOf(r, NOW)).toBe('ready')
  })
})

describe('inOrder', () => {
  it('puts what is under way on top, each part newest first', () => {
    const rows = [
      approved({ id: 1, have: 3, wanted: 3, created: '2026-12-29T00:00:00Z' }),
      request({ id: 2, created: '2026-12-01T00:00:00Z' }),
      request({ id: 3, status: 'Rejected', created: '2026-12-10T00:00:00Z' }),
      approved({ id: 4, have: 1, wanted: 3, created: '2026-12-05T00:00:00Z' }),
    ]
    expect(inOrder(rows, NOW).map((r) => r.id)).toEqual([4, 2, 1, 3])
  })
})

describe('canAskAgain', () => {
  const refused = request({ id: 3, status: 'Rejected' })

  it('is for a refused request, until it was asked for again', () => {
    expect(canAskAgain(refused, [refused])).toBe(true)
    expect(canAskAgain(refused, [refused, request({ id: 9, created: '2026-12-25T00:00:00Z' })])).toBe(false)
    expect(canAskAgain(refused, [refused, request({ id: 9, metadataProviderId: '11', created: '2026-12-25T00:00:00Z' })])).toBe(true)
    // Joined later under an older id.
    expect(canAskAgain(refused, [refused, request({ id: 2, created: '2026-12-25T00:00:00Z' })])).toBe(false)
  })

  it('needs a series to ask for', () => {
    expect(canAskAgain(request({ kind: 'Chapters', status: 'Rejected', metadataProviderId: null }), [])).toBe(false)
    expect(canAskAgain(request({}), [])).toBe(false)
  })
})
