import { http, HttpResponse } from 'msw'
import type { SeriesRequest } from '../../../src/api/requests'
import { api, cover, daysAgo, daysAhead, hoursAgo } from '../api'

/** What the server adds to a request it knows nothing more about. */
export const bareRequest = {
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
} satisfies Partial<SeriesRequest>

const request = (id: number, over: Partial<SeriesRequest>): SeriesRequest => ({
  ...bareRequest,
  id,
  kind: 'NewSeries',
  status: 'Pending',
  userId: 2,
  requestedBy: 'Rin',
  metadataProviderId: String(20000 + id),
  seriesId: null,
  title: 'Starlit Ferry',
  coverUrl: null,
  year: 2023,
  chapterStart: null,
  chapterEnd: null,
  note: null,
  created: hoursAgo(id * 5),
  resolvedAt: null,
  resolvedBy: null,
  resolutionNote: null,
  queuedCount: null,
  editedAt: null,
  editedBy: null,
  originalChapterStart: null,
  originalChapterEnd: null,
  people: [
    { id: over.userId ?? 2, name: over.requestedBy ?? 'Rin', note: over.note ?? null, created: hoursAgo(id * 5) },
  ],
  mine: (over.userId ?? 2) === 2,
  ...over,
})

export const pendingRequests: SeriesRequest[] = [
  request(1, {
    title: 'Starlit Ferry',
    coverUrl: cover('Starlit Ferry'),
    note: 'A friend recommended this one.\nIt has a short run, so it should be quick to fetch.',
    type: 'manga',
    publicationStatus: 'Completed',
    chapterCount: 220,
    synopsis:
      'The last ferry of the night crosses a lake that is on no map. Its pilot takes one passenger at a time, and each of them pays with something they had forgotten they owned. When a girl boards with nothing to give, the pilot has to decide what the crossing is worth, and what waits on the far shore.',
  }),
  request(2, {
    kind: 'Chapters',
    seriesId: 6,
    title: 'Ashen Crown Regression',
    coverUrl: cover(6),
    year: 2020,
    requestedBy: 'Theo',
    userId: 3,
    chapterStart: 151,
    chapterEnd: 203,
    originalChapterStart: 151,
    originalChapterEnd: 203,
  }),
  request(3, {
    title: 'Moth Orchard: The Collected Tales of the Lantern Wardens and Their Long Winter',
    coverUrl: cover('Moth Orchard'),
    year: null,
    requestedBy: 'Mina',
    userId: 4,
    chapterStart: 12,
    chapterEnd: null,
    editedAt: hoursAgo(2),
    editedBy: 'Maki',
    originalChapterStart: null,
    originalChapterEnd: null,
  }),
  request(4, {
    kind: 'Chapters',
    seriesId: 9,
    title: 'Grave Robber of the Seventh Hall',
    coverUrl: cover(9),
    year: 2024,
    chapterStart: 5,
    chapterEnd: 5,
    originalChapterStart: 5,
    originalChapterEnd: 5,
  }),
]

export const processingRequest = request(5, {
  status: 'Processing',
  title: 'Tidewater Almanac',
  coverUrl: cover('Tidewater Almanac'),
  year: 2021,
})

export const resolvedRequests: SeriesRequest[] = [
  request(6, {
    status: 'Approved',
    kind: 'Chapters',
    seriesId: 1,
    title: 'Lanterns Over Kasumi',
    coverUrl: cover(1),
    year: 2021,
    chapterStart: 132,
    chapterEnd: 142,
    originalChapterStart: 132,
    originalChapterEnd: 142,
    resolvedAt: daysAgo(1),
    resolvedBy: 'Maki',
    queuedCount: 11,
    created: daysAgo(2),
  }),
  request(7, {
    status: 'Approved',
    seriesId: 11,
    title: 'Neon Shrine Maiden',
    coverUrl: cover(11),
    year: 2022,
    resolvedAt: daysAgo(3),
    resolvedBy: 'Maki',
    queuedCount: 0,
    resolutionNote: 'Already had most of it, queued the rest',
    created: daysAgo(4),
  }),
  request(8, {
    status: 'Rejected',
    title: 'Paper Crane Cartel',
    coverUrl: cover('Paper Crane Cartel'),
    year: 2019,
    requestedBy: 'Theo',
    userId: 3,
    resolvedAt: daysAgo(5),
    resolvedBy: 'Maki',
    resolutionNote: 'Not available from any enabled source',
    created: daysAgo(6),
  }),
]

export const allRequests: SeriesRequest[] = [...pendingRequests, processingRequest, ...resolvedRequests]

/** What a non-admin sees: only their own requests, whatever their status. */
export const ownRequests: SeriesRequest[] = allRequests.filter((r) => r.userId === 2)

export const requestsFor = (status: string | null, source: SeriesRequest[] = allRequests) =>
  status === 'pending'
    ? source.filter((r) => r.status === 'Pending' || r.status === 'Processing')
    : status === 'resolved'
      ? source.filter((r) => r.status === 'Approved' || r.status === 'Rejected')
      : source

/** What a member sees of the ways a request can go, besides those above. */
export const followedRequests: SeriesRequest[] = [
  request(20, { title: 'Starlit Ferry', coverUrl: cover('Starlit Ferry'), created: hoursAgo(3), chapterCount: 48, others: 1 }),
  request(21, {
    status: 'Approved',
    title: 'Neon Shrine Maiden',
    coverUrl: cover(11),
    seriesId: 11,
    created: daysAgo(2),
    chapterCount: 220,
    resolvedBy: 'Maki',
    have: 58,
    wanted: 220,
    waiting: 160,
    firstChapterId: 1101,
    firstChapterNumber: 1,
  }),
  request(22, {
    status: 'Approved',
    kind: 'Chapters',
    title: 'Lanterns Over Kasumi',
    coverUrl: cover(1),
    seriesId: 1,
    created: daysAgo(4),
    chapterStart: 132,
    chapterEnd: 142,
    resolvedBy: 'Maki',
    have: 11,
    wanted: 11,
    waiting: 0,
    firstChapterId: 132,
    firstChapterNumber: 132,
  }),
  request(23, {
    status: 'Rejected',
    title: 'Paper Crane Cartel',
    coverUrl: cover('Paper Crane Cartel'),
    created: daysAgo(6),
    resolvedBy: 'Maki',
    resolutionNote: 'Only the raws exist so far.',
  }),
  request(24, {
    status: 'Approved',
    title: 'Tidewater Almanac',
    coverUrl: cover('Tidewater Almanac'),
    hidden: true,
    created: daysAgo(8),
    resolvedBy: 'Maki',
  }),
  request(25, {
    title: 'Moth Orchard: The Collected Tales of the Lantern Wardens and Their Long Winter',
    coverUrl: null,
    created: daysAgo(9),
    returnsAt: daysAhead(21),
  }),
]

const find = (id: unknown) => allRequests.find((r) => r.id === Number(id)) ?? pendingRequests[0]
const inAMonth = () => new Date(Date.now() + 30 * 86_400_000).toISOString()

export const requestsHandlers = [
  http.get(api('/requests/asked'), () => HttpResponse.json([])),
  http.get(api('/requests'), ({ request: req }) =>
    HttpResponse.json(requestsFor(new URL(req.url).searchParams.get('status'))),
  ),
  http.post(api('/requests'), async ({ request: req }) => {
    const body = (await req.json()) as { kind: SeriesRequest['kind']; chapterStart?: number | null; chapterEnd?: number | null; note?: string | null }
    return HttpResponse.json(
      request(50, {
        kind: body.kind,
        chapterStart: body.chapterStart ?? null,
        chapterEnd: body.chapterEnd ?? null,
        note: body.note ?? null,
      }),
    )
  }),
  http.put(api('/requests/:id'), async ({ request: req, params }) => {
    const body = (await req.json()) as { chapterStart: number | null; chapterEnd: number | null }
    const found = find(params.id)
    return HttpResponse.json({ ...found, ...body, editedAt: hoursAgo(0), editedBy: 'Maki' })
  }),
  http.get(api('/requests/missing'), () => HttpResponse.json({ 2: 18, 4: 0 })),
  http.get(api('/requests/:id/reasons'), () =>
    HttpResponse.json({
      onlyRaws: 'Only the raws exist so far. Ask again when it is translated.',
      noRoom: 'There is no room for it right now.',
      notForUs: "It doesn't fit this library.",
      haveIt: 'This series is already in the library.',
    }),
  ),
  http.post(api('/requests/:id/later'), ({ params }) => HttpResponse.json({ ...find(params.id), returnsAt: inAMonth() })),
  http.delete(api('/requests/:id/later'), ({ params }) => HttpResponse.json({ ...find(params.id), returnsAt: null })),
  http.post(api('/requests/:id/approve'), ({ params }) => {
    const found = find(params.id)
    return HttpResponse.json({ ...found, status: 'Approved', resolvedBy: 'Maki', resolvedAt: hoursAgo(0), queuedCount: 24 })
  }),
  http.post(api('/requests/:id/reject'), ({ params }) => {
    const found = find(params.id)
    return HttpResponse.json({ ...found, status: 'Rejected', resolvedBy: 'Maki', resolvedAt: hoursAgo(0) })
  }),
  http.delete(api('/requests/:id'), () => new HttpResponse(null, { status: 204 })),
]
