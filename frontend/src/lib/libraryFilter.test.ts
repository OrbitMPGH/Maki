import { expect, test } from 'vitest'
import type { LibraryFilterSpec, SeriesDto } from '../api/types'
import { DEFAULT_SPEC, filterLibrary, tallySeries, type LibraryFilterContext } from './libraryFilter'

/** The cases of tests/Maki.Api.Tests/LibraryFilterEvaluatorTests.cs, so both sides agree. */

const TRACKING: LibraryFilterContext = { readTracking: true, onDevice: null }
const daysAgo = (days: number) => new Date(Date.now() - days * 86_400_000).toISOString()

const row = (id: number, over: Partial<SeriesDto> = {}): SeriesDto => ({
  id,
  title: `Series ${id}`,
  displayTitle: `Series ${id}`,
  sortTitle: `series ${id}`,
  originalTitle: null,
  status: 'Ongoing',
  type: 'manga',
  overview: null,
  year: 2020,
  genres: [],
  metadataTags: [],
  contentRating: 'safe',
  tagIds: [],
  monitored: true,
  monitorNewItems: 'All',
  rootFolderId: 1,
  folderName: `Series ${id}`,
  rootFolderPath: null,
  coverUrl: null,
  totalChapters: null,
  totalVolumes: null,
  authorStory: null,
  authorArt: null,
  publisher: null,
  rating: null,
  mangaBakaId: null,
  aniListId: null,
  malId: null,
  kitsuId: null,
  numberingClash: null,
  added: daysAgo(id),
  wantedChapterCount: 10,
  chapterFileCount: 10,
  removedChapterCount: 0,
  readFileCleanup: 'Default',
  readFileCleanupActive: false,
  pageConversion: 'Default',
  upgradeProfileId: null,
  lastUpgradeScan: null,
  lockedFields: [],
  pendingProposalId: null,
  knownChapterCount: 10,
  queuedCount: 0,
  downloadingCount: 0,
  hasAnime: false,
  animeName: null,
  animeStart: null,
  animeEnd: null,
  readChapterCount: null,
  sourceMatchPending: false,
  importLinkPending: false,
  incognito: 'Off',
  notificationMode: 'Default',
  readingStatus: 'PlanToRead',
  readingStatusAuto: false,
  archivedAt: null,
  archivedByUserId: null,
  ...over,
})

const ids = (rows: SeriesDto[], spec: Partial<LibraryFilterSpec>, ctx = TRACKING) =>
  filterLibrary(rows, { ...DEFAULT_SPEC, ...spec }, ctx).map((s) => s.id)

test('the empty spec gives the same list in the same order', () => {
  const rows = [row(3), row(1), row(2, { status: 'Completed', contentRating: null, year: null, type: null })]
  expect(filterLibrary(rows, DEFAULT_SPEC, TRACKING)).toEqual(rows)
  expect(filterLibrary(rows, {} as LibraryFilterSpec, TRACKING)).toEqual(rows)
})

test('search, order and grouping change nothing here', () => {
  expect(ids([row(2), row(1)], { query: 'nothing like it', sort: 'title', sortDir: 'desc', groupBy: 'type' })).toEqual([2, 1])
})

test('tags match any or all, leave out, and untagged only ignores both', () => {
  const rows = [row(1, { tagIds: [1, 2] }), row(2, { tagIds: [1] }), row(3)]
  expect(ids(rows, { tagIds: [1, 2] })).toEqual([1, 2])
  expect(ids(rows, { tagIds: [1, 2], tagMatch: 'all' })).toEqual([1])
  expect(ids(rows, { excludeTagIds: [2] })).toEqual([2, 3])
  expect(ids(rows, { tagIds: [1], untaggedOnly: true })).toEqual([3])
})

test('status takes several, and an older filter has one', () => {
  const rows = [row(1), row(2, { status: 'Hiatus' }), row(3, { status: 'Completed' })]
  expect(ids(rows, { statuses: ['Hiatus', 'Ongoing'] })).toEqual([1, 2])
  expect(ids(rows, { statuses: ['Hiatus'] })).toEqual([2])
  expect(ids(rows, { status: 'Completed' })).toEqual([3])
  expect(ids(rows, { status: 'Completed', statuses: undefined })).toEqual([3])
  expect(ids(rows, { status: 'Completed', statuses: ['Ongoing', 'Hiatus'] })).toEqual([1, 2])
  expect(ids(rows, { statuses: ['Paused'] })).toEqual([])
  expect(ids(rows, { statuses: ['Paused', 'Hiatus'] })).toEqual([2])
})

test('genres, types and the reading status', () => {
  const rows = [
    row(1, { genres: ['Action'], type: 'manhwa' }),
    row(2, { genres: ['Action', 'Drama'], readingStatus: 'Reading' }),
    row(3, { type: null }),
  ]
  expect(ids(rows, { genres: ['Action'] })).toEqual([1, 2])
  expect(ids(rows, { genres: ['Action', 'Drama'], genreMatch: 'all' })).toEqual([2])
  expect(ids(rows, { excludeGenres: ['Drama'] })).toEqual([1, 3])
  expect(ids(rows, { types: ['manhwa', 'other'] })).toEqual([1])
  expect(ids(rows, { readingStatuses: ['Reading'] })).toEqual([2])
  expect(ids(rows, { readingStatuses: ['Reading', 'PlanToRead'] })).toEqual([1, 2, 3])
})

test('metadata tags match any or all', () => {
  const rows = [row(1, { metadataTags: ['Guilds', 'Towers'] }), row(2, { metadataTags: ['Guilds'] }), row(3)]
  expect(ids(rows, { metadataTags: ['Guilds', 'Towers'] })).toEqual([1, 2])
  expect(ids(rows, { metadataTags: ['Guilds', 'Towers'], metadataTagMatch: 'all' })).toEqual([1])
})

test('a content rating leaves out a series that has none', () => {
  const rows = [row(1), row(2, { contentRating: 'erotica' }), row(3, { contentRating: null })]
  expect(ids(rows, { contentRatings: ['safe'] })).toEqual([1])
})

test('the rating reads the so far score when there is no final one', () => {
  const rows = [row(1, { rating: 8 }), row(2, { provisionalRating: 6 }), row(3)]
  expect(ids(rows, { ratingState: 'unrated' })).toEqual([3])
  expect(ids(rows, { ratingState: 'rated' })).toEqual([1, 2])
  expect(ids(rows, { ratingState: 'rated', ratingMin: 7 })).toEqual([1])
  // The window belongs to "rated" alone.
  expect(ids(rows, { ratingMin: 7 })).toEqual([1, 2, 3])
})

test('a half point window compares decimal ratings', () => {
  const rows = [row(1, { rating: 7.8 }), row(2, { rating: 7.4 })]
  expect(ids(rows, { ratingState: 'rated', ratingMin: 7.5 })).toEqual([1])
  expect(ids(rows, { ratingState: 'rated', ratingMax: 7.5 })).toEqual([2])
})

test('a narrowed community window drops series without a score', () => {
  const rows = [row(1, { communityRating: 8.6 }), row(2, { communityRating: 5 }), row(3)]
  expect(ids(rows, { communityRatingMin: 7 })).toEqual([1])
  expect(ids(rows, { communityRatingMax: 6 })).toEqual([2])
})

test('missing chapters count removed files as had', () => {
  const rows = [
    row(1, { chapterFileCount: 6 }),
    row(2, { chapterFileCount: 6, removedChapterCount: 4 }),
    row(3, { wantedChapterCount: 0, knownChapterCount: 12, chapterFileCount: 0 }),
  ]
  expect(ids(rows, { completeness: 'behind' })).toEqual([1, 3])
  expect(ids(rows, { completeness: 'complete' })).toEqual([2])
})

test('the chapter window reads files or the total, and the year window drops unknown years', () => {
  const rows = [
    row(1, { chapterFileCount: 3, wantedChapterCount: 40 }),
    row(2, { chapterFileCount: 30, wantedChapterCount: 30, year: null }),
  ]
  expect(ids(rows, { chapterMax: 10 })).toEqual([1])
  expect(ids(rows, { chapterMin: 35, chapterMode: 'total' })).toEqual([1])
  expect(ids(rows, { yearMin: 2000 })).toEqual([1])
  expect(ids(rows, { yearMax: 2010 })).toEqual([])
})

test('the read window counts a series nobody read as zero', () => {
  const rows = [row(1, { readChapterCount: 5 }), row(2, { readChapterCount: 10 }), row(3)]
  expect(ids(rows, { readMin: 50 })).toEqual([1, 2])
  expect(ids(rows, { readMax: 60 })).toEqual([1, 3])
  expect(ids(rows, { readMax: 60 }, { ...TRACKING, readTracking: false })).toEqual([1, 2, 3])
})

test('source state, sources and file sources', () => {
  const rows = [
    row(1, { sources: ['a', 'b'], enabledSources: ['a', 'b'] }),
    row(2, { sources: ['a', 'b'], enabledSources: ['a'], fileSources: ['b'] }),
    row(3, { sources: ['a'], enabledSources: [] }),
    row(4),
  ]
  expect(ids(rows, { sourceState: 'none' })).toEqual([4])
  expect(ids(rows, { sourceState: 'hasDisabled' })).toEqual([2, 3])
  expect(ids(rows, { sourceState: 'noneEnabled' })).toEqual([3])
  expect(ids(rows, { sourceState: 'hasEnabled' })).toEqual([1, 2])
  expect(ids(rows, { sources: ['a', 'b'], sourceMatch: 'all' })).toEqual([1, 2])
  expect(ids(rows, { fileSources: ['b'] })).toEqual([2])
})

test('monitoring, profile, folders and the switches of a series', () => {
  const rows = [
    row(1, { upgradeProfileId: 7, rootFolderId: 2, incognito: 'Full' }),
    row(2, { monitored: false, notificationMode: 'Muted', hasAnime: true }),
    row(3, { pageConversion: 'High', numberingClash: 'a|b' }),
  ]
  expect(ids(rows, { monitored: 'unmonitored' })).toEqual([2])
  expect(ids(rows, { monitored: 'monitored' })).toEqual([1, 3])
  expect(ids(rows, { qualityProfile: 'default' })).toEqual([2, 3])
  expect(ids(rows, { qualityProfile: '7' })).toEqual([1])
  expect(ids(rows, { rootFolderIds: [2] })).toEqual([1])
  expect(ids(rows, { incognito: 'on' })).toEqual([1])
  expect(ids(rows, { incognito: 'off' })).toEqual([2, 3])
  expect(ids(rows, { muted: 'muted' })).toEqual([2])
  expect(ids(rows, { muted: 'unmuted' })).toEqual([1, 3])
  expect(ids(rows, { anime: 'has' })).toEqual([2])
  expect(ids(rows, { anime: 'none' })).toEqual([1, 3])
  expect(ids(rows, { numberingClash: 'clash' })).toEqual([3])
  expect(ids(rows, { numberingClash: 'none' })).toEqual([1, 2])
  expect(ids(rows, { overrides: ['pageConversion'] })).toEqual([3])
  expect(ids(rows, { overrides: ['readCleanup'] })).toEqual([])
})

test('credits split on commas, publishers match exactly, and added within some days', () => {
  const rows = [row(1, { authorStory: 'Ito, Kanno', publisher: 'Kodansha' }), row(40, { authorArt: 'Kanno' })]
  expect(ids(rows, { credits: ['Kanno'] })).toEqual([1, 40])
  expect(ids(rows, { credits: ['Kan'] })).toEqual([])
  expect(ids(rows, { publishers: ['Kodansha'] })).toEqual([1])
  expect(ids(rows, { addedWithinDays: 30 })).toEqual([1])
})

test('the series on this device', () => {
  const rows = [row(1), row(2, { status: 'Completed' }), row(3)]
  const onDevice = new Set([2, 3])
  expect(ids(rows, {}, { ...TRACKING, onDevice })).toEqual([2, 3])
  expect(ids(rows, { statuses: ['Ongoing'] }, { ...TRACKING, onDevice })).toEqual([3])
  expect(ids(rows, {}, { ...TRACKING, onDevice: new Set() })).toEqual([])
})

test('every filter at once keeps the one series that passes them all', () => {
  const good: Partial<SeriesDto> = {
    status: 'Hiatus', type: 'manhwa', readingStatus: 'Reading', tagIds: [1], genres: ['Action'], metadataTags: ['Guilds'],
    contentRating: 'safe', rating: 8, communityRating: 8, upgradeProfileId: 7, chapterFileCount: 6, readChapterCount: 3,
    year: 2015, authorStory: 'Ito', publisher: 'Kodansha', rootFolderId: 2, incognito: 'Full', notificationMode: 'Muted',
    hasAnime: true, numberingClash: 'a|b', pageConversion: 'High', sources: ['a'], enabledSources: ['a'], fileSources: ['a'],
  }
  const spec: Partial<LibraryFilterSpec> = {
    statuses: ['Hiatus'], types: ['manhwa'], readingStatuses: ['Reading'], tagIds: [1], excludeTagIds: [9], genres: ['Action'],
    excludeGenres: ['Drama'], metadataTags: ['Guilds'], contentRatings: ['safe'], ratingState: 'rated', ratingMin: 7,
    communityRatingMin: 7, monitored: 'monitored', qualityProfile: '7', completeness: 'behind', yearMin: 2010, yearMax: 2020,
    credits: ['Ito'], publishers: ['Kodansha'], rootFolderIds: [2], incognito: 'on', muted: 'muted', anime: 'has',
    numberingClash: 'clash', overrides: ['pageConversion'], addedWithinDays: 30, sourceState: 'hasEnabled', sources: ['a'],
    fileSources: ['a'], chapterMin: 5, chapterMax: 8, readMin: 10, readMax: 90,
  }
  // Each of the others fails a single filter.
  const failing: Partial<SeriesDto>[] = [
    { status: 'Ongoing' }, { type: null }, { readingStatus: 'Dropped' }, { tagIds: [] }, { tagIds: [1, 9] }, { genres: [] },
    { genres: ['Action', 'Drama'] }, { metadataTags: [] }, { contentRating: null }, { rating: null }, { communityRating: null },
    { monitored: false }, { upgradeProfileId: null }, { removedChapterCount: 4 }, { year: null }, { authorStory: null },
    { publisher: null }, { rootFolderId: 1 }, { incognito: 'Off' }, { notificationMode: 'All' }, { hasAnime: false },
    { numberingClash: null }, { pageConversion: 'Default' }, { added: daysAgo(90) }, { enabledSources: [] }, { sources: ['b'] },
    { fileSources: [] }, { chapterFileCount: 4 }, { readChapterCount: null },
  ]
  const rows = [row(1, good), ...failing.map((over, i) => row(i + 2, { ...good, added: daysAgo(1), ...over }))]
  expect(ids(rows, spec)).toEqual([1])
})

test('unknown values of an old spec', () => {
  const rows = [row(1), row(2, { type: null })]
  // A choice this build doesn't know filters nothing, a list value it doesn't know matches nothing.
  expect(ids(rows, { sourceState: 'someday', ratingState: 'maybe' })).toEqual([1, 2])
  expect(ids(rows, { readingStatuses: ['Paused' as never] })).toEqual([])
  // Fields that came later are missing or null in what an older build saved.
  const old = { query: '', status: 'Ongoing', types: ['manga'], tagIds: null, sort: 'title' } as unknown as LibraryFilterSpec
  expect(filterLibrary(rows, old, TRACKING).map((s) => s.id)).toEqual([1])
  const nulls = Object.fromEntries(Object.keys(DEFAULT_SPEC).map((key) => [key, null])) as unknown as LibraryFilterSpec
  expect(filterLibrary(rows, nulls, TRACKING).map((s) => s.id)).toEqual([1, 2])
})

test('the figures of a list', () => {
  expect(tallySeries([])).toEqual({ total: 0, monitored: 0, downloaded: 0, missing: 0 })
  const rows = [
    row(1, { chapterFileCount: 6 }),
    row(2, { monitored: false, chapterFileCount: 12 }),
    row(3, { chapterFileCount: 5, removedChapterCount: 2 }),
  ]
  // The second has more than it wants, which takes nothing off what the others miss.
  expect(tallySeries(rows)).toEqual({ total: 3, monitored: 2, downloaded: 23, missing: 7 })
})
