import { HOME_HERO_DEFAULTS, HOME_SECTIONS, HOME_SECTION_OPTIONS } from '../../../src/api/hooks'
import type { HomeReadingItem, HomeRecentSeriesItem, HomeSection, ProgressSummary, RecommendationItem, RecommendationsResult, UiSettings } from '../../../src/api/hooks'
import type { CustomRail, CustomRailItems } from '../../../src/api/customRails'
import type { HomeAnimeResumeItem, HomeAnimeResumePage } from '../../../src/api/animeResume'
import type { SeriesDto } from '../../../src/api/types'
import { cover, daysAgo, hoursAgo, minutesAgo } from '../api'
import { baseSeriesDto, catalogue, uiSettings, type CatalogueEntry } from '../shared'

const OBTAINED_OVERRIDES: Record<number, number> = { 3: 60, 6: 180 }
const NEW_CHAPTERS: Record<number, number> = { 1: 3, 3: 4 }
const QUEUED: Record<number, { queued: number; downloading: number }> = { 3: { queued: 4, downloading: 2 }, 9: { queued: 0, downloading: 1 } }

function toSeries(e: CatalogueEntry): SeriesDto {
  const have = OBTAINED_OVERRIDES[e.id] ?? e.chapters
  const queue = QUEUED[e.id] ?? { queued: 0, downloading: 0 }
  return baseSeriesDto(e, {
    monitored: e.id !== 11, chapterFileCount: have, queuedCount: queue.queued, downloadingCount: queue.downloading,
    hasAnime: e.id === 7, animeName: e.id === 7 ? 'Clockwork Tea House: The Animation' : null,
    readChapterCount: e.id === 8 ? null : Math.min(e.read, have),
    sources: [e.source], enabledSources: [e.source], fileSources: [e.source],
    lastReadAt: e.read > 0 ? daysAgo(e.id) : null, lastDownloadedAt: hoursAgo(e.id * 5),
    newChapterCount: NEW_CHAPTERS[e.id] ?? 0, communityRating: e.rating,
  })
}

export const librarySeries: SeriesDto[] = catalogue.map(toSeries)

const ACCENTS: Record<number, string | null> = { 1: '#d98a3d', 6: '#7a5bd1', 3: '#3f8f9b', 9: '#b8453f', 7: '#4f9a62', 11: '#c24f9a', 4: null }

const reading = (seriesId: number, chapter: number, page: number, pageCount: number, unreadChapters: number, lastReadAt: string, overrides: Partial<HomeReadingItem> = {}): HomeReadingItem => ({
  seriesId, seriesTitle: catalogue.find((s) => s.id === seriesId)!.title, coverUrl: cover(seriesId),
  chapterId: seriesId * 1000 + chapter, chapterLabel: `Chapter ${chapter}`, page, pageCount, lastReadAt, unreadChapters,
  coverAccent: ACCENTS[seriesId] ?? null, ...overrides,
})

export const notStarted: HomeReadingItem[] = [
  reading(7, 13, 0, 21, 107, daysAgo(9)),
  reading(4, 62, 0, 26, 2, daysAgo(15), { coverAccent: null }),
  reading(2, 97, 0, 20, 1, daysAgo(21), { coverUrl: null }),
]

export const continueReading: HomeReadingItem[] = [
  reading(1, 132, 11, 24, 11, minutesAgo(38)), reading(6, 151, 3, 19, 53, hoursAgo(6)),
  reading(3, 41, 0, 0, 20, daysAgo(1)), reading(9, 19, 14, 22, 4, daysAgo(2)),
  reading(11, 21, 7, 18, 37, daysAgo(4)), ...notStarted,
]

const recent = (seriesId: number, hours: number, newChapterCount: number, newestChapterLabel: string | null, readChapterId: number | null): HomeRecentSeriesItem => ({
  seriesId, seriesTitle: catalogue.find((s) => s.id === seriesId)!.title, coverUrl: cover(seriesId),
  addedAt: hoursAgo(hours), newChapterCount, newestChapterLabel, readChapterId,
})

export const recentlyAdded: HomeRecentSeriesItem[] = [
  recent(5, 2, 1, 'Chapter 34', 5034), recent(9, 5, 2, 'Chapter 22', 9021), recent(1, 9, 3, 'Chapter 142', 1132),
  recent(3, 20, 12, 'Chapter 88', 3041), recent(10, 52, 1, 'Chapter 48', null), recent(12, 130, 4, null, 12076),
  recent(11, 200, 6, 'Chapter 57', 11021),
]

const PICKS: [string, string[]][] = [
  ['Hollow Orchard Postman', ['Drama', 'Romance']], ['Starlight Boarding House', ['Slice of Life', 'Comedy']],
  ['The Salt Cartographer', ['Adventure', 'Fantasy']], ['Midnight Ramen Brigade', ['Comedy', 'Slice of Life']],
  ['Crimson Tide Academy', ['Action', 'School Life']], ['Whispering Library of Ou', ['Mystery', 'Fantasy']],
  ['Last Bus to Kiyomizu', ['Romance', 'Slice of Life']], ['The Dragon Tailor Apprentice', ['Fantasy', 'Adventure']],
  ['Pale Bloom Protocol', ['Sci-Fi', 'Action']], ['Orbit Cafe Closing Time', ['Slice of Life', 'Romance']],
  ['Seven Bells of Harrowfield', ['Horror', 'Mystery']], ['A Fox in the Weather Office', ['Comedy', 'Supernatural']],
  ['Tidewater Samurai Club', ['Sports', 'Historical']], ['Glass Harbor Nocturne', ['Drama', 'Mystery']],
]

export function catalogueItem(n: number, overrides: Partial<RecommendationItem> = {}): RecommendationItem {
  const [title, matchedGenres] = PICKS[n % PICKS.length]
  const art = cover(title)
  return {
    providerId: String(20000 + n), title, coverUrl: art, thumbUrl: art, thumbUrlHiDpi: art,
    year: 2015 + (n % 10), description: 'An invented catalogue entry used by the Home stories.',
    status: n % 4 === 0 ? 'Completed' : 'Ongoing', rating: 68 + ((n * 7) % 25), totalChapters: 30 + n * 11,
    matchedGenres, matchedTags: n % 3 === 0 ? ['Found Family', 'Travel'] : n % 3 === 1 ? ['Workplace'] : [],
    authorMatch: n % 5 === 0, relationKind: null, relatedToTitle: null,
    becauseOfTitle: n % 2 === 0 ? catalogue[n % 6].title : null, ...overrides,
  }
}

export const popularPicks: RecommendationItem[] = [
  ...PICKS.map((_, n) => catalogueItem(n)),
  catalogueItem(20, { providerId: String(catalogue[2].mangaBakaId), title: catalogue[2].title, thumbUrl: cover(3), thumbUrlHiDpi: cover(3), coverUrl: cover(3) }),
]

export const recommendedPicks: RecommendationItem[] = [
  catalogueItem(1, { relationKind: 'Sequel', relatedToTitle: catalogue[4].title, relatedToId: String(catalogue[4].mangaBakaId), becauseOfTitle: null }),
  catalogueItem(2, { authorMatch: true, becauseOfTitle: null }),
  catalogueItem(3, { coRead: true, coReadWithTitle: catalogue[1].title, coReadWithId: String(catalogue[1].mangaBakaId), becauseOfTitle: null, authorMatch: false }),
  catalogueItem(4), catalogueItem(5, { tasteMatch: true, becauseOfTitle: null, authorMatch: false }),
  ...[6, 7, 8, 9, 10].map((n) => catalogueItem(n)),
]

export const recommendationsResult: RecommendationsResult = {
  related: [], similar: recommendedPicks, generatedAt: hoursAgo(3), page: 0, hasMore: false, poolVersion: 'story-pool',
}

const animeLibrary = (seriesId: number, coveredTo: number, animeTitle: string): HomeAnimeResumeItem => ({
  seriesId, mangaBakaId: 9000 + seriesId, seriesTitle: catalogue.find((s) => s.id === seriesId)!.title,
  coverUrl: cover(seriesId), animeTitle, score: 8.1, coveredTo, coveredLabel: `Ch. ${coveredTo}`,
  resumeChapterId: seriesId * 1000 + coveredTo + 1, resumeChapterLabel: `Ch. ${coveredTo + 1}`, catalogue: null,
})

const animeCatalogue = (n: number, coveredTo: number): HomeAnimeResumeItem => {
  const item = catalogueItem(n)
  return {
    seriesId: null, mangaBakaId: Number(item.providerId), seriesTitle: item.title, coverUrl: item.thumbUrl,
    animeTitle: `${item.title} (TV)`, score: 7.6, coveredTo, coveredLabel: `Ch. ${coveredTo}`,
    resumeChapterId: null, resumeChapterLabel: null, catalogue: item,
  }
}

export const animeResumeItems: HomeAnimeResumeItem[] = [
  animeLibrary(7, 24, 'Clockwork Tea House: The Animation'), animeLibrary(11, 36, 'Neon Shrine Maiden Season 1'),
  animeLibrary(1, 60, 'Lanterns Over Kasumi'), animeCatalogue(2, 18), animeCatalogue(6, 42),
]

export const animeResumeAll: HomeAnimeResumeItem[] = [
  ...animeResumeItems, animeLibrary(6, 88, 'Ashen Crown Regression Part 1'),
  animeCatalogue(8, 12), animeCatalogue(9, 30), animeCatalogue(10, 54),
]

export const animeResumePage: HomeAnimeResumePage = { items: animeResumeItems, total: animeResumeAll.length }
export const animeResumeAllPage: HomeAnimeResumePage = { items: animeResumeAll, total: animeResumeAll.length }

export const progressSummary: ProgressSummary = {
  enabled: true, showStreaks: true,
  level: { level: 12, xp: 4820, intoLevel: 320, levelSpan: 700, nextLevelXp: 5200, progress: 320 / 700 },
  chaptersRead: 1284, readingSeconds: 213_000, seriesFinished: 9, daysRead: 118, currentStreak: 6, longestStreak: 31,
  earned: 14, total: 38, recent: [], goals: [{ id: 1, period: 'Week', metric: 'Chapters', target: 20, progress: 14 }],
}

export const customRails: CustomRail[] = [
  { id: 1, name: 'Unread favourites', placement: 'home', spec: { source: 'library', sort: 'read' }, sortOrder: 0 },
  { id: 2, name: 'Cozy picks', placement: 'home', spec: { source: 'recommendations', filters: { genres: ['Slice of Life'] }, seeds: [{ id: catalogue[1].mangaBakaId, title: catalogue[1].title }], obscurity: 0.2, diversity: 0.4 }, sortOrder: 1 },
  { id: 3, name: 'Top rated romance', placement: 'home', spec: { source: 'catalogue', filters: { genres: ['Romance'] }, sort: 'rating', excludeOwned: true }, sortOrder: 2 },
]

export function railItems(rail: CustomRail, limit: number): CustomRailItems {
  if (rail.spec.source === 'library') return { source: 'library', items: [], seriesIds: [5, 9, 1, 3, 10, 12].slice(0, limit) }
  if (rail.spec.source === 'recommendations') return { source: 'recommendations', items: recommendedPicks.slice(0, limit), seriesIds: [] }
  return { source: 'catalogue', items: popularPicks.slice(0, limit), seriesIds: [] }
}

export interface HomeUiOptions {
  off?: string[]
  rails?: number[]
  hero?: { continue?: boolean }
  order?: string[]
  options?: Record<string, Record<string, boolean>>
}

export function homeUi(options: HomeUiOptions = {}): UiSettings {
  const { off = [], rails = [], hero = {}, order = [], options: switches = {} } = options
  const keys = [...order, ...HOME_SECTIONS.filter((k) => !order.includes(k))]
  const sections = [
    ...keys.map((key) => ({
      key, enabled: !off.includes(key),
      hero: key in HOME_HERO_DEFAULTS ? (hero[key as 'continue'] ?? HOME_HERO_DEFAULTS[key]) : null,
      panels: null,
      options: key in HOME_SECTION_OPTIONS ? { ...HOME_SECTION_OPTIONS[key], ...(switches[key] ?? {}) } : null,
    })),
    ...rails.map((id) => ({ key: `rail:${id}`, enabled: true, hero: null, panels: null, options: null })),
  ] as HomeSection[]
  return { ...uiSettings, homeLayout: { enabled: true, sections } }
}
