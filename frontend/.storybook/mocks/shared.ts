import { http, HttpResponse } from 'msw'
import {
  DISCOVER_SECTIONS, HOME_HERO_DEFAULTS, HOME_SECTIONS,
  type HealthIssue, type MetadataSettings, type SetupStatus, type UiSettings,
} from '../../src/api/hooks'
import type { QueueSummaryDto, SeriesDto } from '../../src/api/types'
import { adminMe, api, cover, daysAgo, emptyApi, getRoutes, putJson } from './api'
import type { RatingSettings } from '../../src/api/ratings'
import { imageHandlers } from './images'

export interface CatalogueEntry {
  id: number
  title: string
  nativeTitle: string
  author: string
  artist: string
  year: number
  status: 'Ongoing' | 'Completed' | 'Hiatus' | 'Cancelled'
  type: 'Manga' | 'Manhwa' | 'Manhua'
  chapters: number
  read: number
  rating: number
  genres: string[]
  tags: string[]
  synopsis: string
  source: string
  mangaBakaId: number
}

const cat = (
  id: number, title: string, nativeTitle: string, author: string, artist: string, year: number,
  status: CatalogueEntry['status'], type: CatalogueEntry['type'], chapters: number, read: number,
  rating: number, genres: string[], tags: string[], synopsis: string, source: string,
): CatalogueEntry => ({
  id, title, nativeTitle, author, artist, year, status, type, chapters, read, rating,
  genres, tags, synopsis, source, mangaBakaId: 10000 + id,
})

export const catalogue: CatalogueEntry[] = [
  cat(1, 'Lanterns Over Kasumi', '霞の上の灯籠', 'Aoi Mizuhara', 'Aoi Mizuhara', 2021, 'Ongoing', 'Manga', 142, 131, 8.7, ['Fantasy', 'Adventure', 'Drama'], ['Found Family', 'Travel', 'Magic'], 'A lamplighter who can read the memories caught in flame follows a festival caravan across a valley that forgets itself every winter.', 'MangaDex'),
  cat(2, 'The Ninth Kitchen', '第九の厨房', 'Haru Takeda', 'Mei Okabe', 2019, 'Completed', 'Manga', 96, 96, 8.2, ['Slice of Life', 'Comedy'], ['Cooking', 'Workplace'], 'Eight kitchens closed under her. The ninth is a ramen stall in a train station, and it is not closing.', 'MangaDex'),
  cat(3, 'Iron Petal Academy', '철꽃 아카데미', 'Seo Jiwon', 'Kang Min', 2022, 'Ongoing', 'Manhwa', 88, 40, 7.9, ['Action', 'School Life', 'Fantasy'], ['Mecha', 'Rivals'], 'The academy trains pilots for machines that bloom. The scholarship student was supposed to be a mechanic.', 'Asura Scans'),
  cat(4, 'Paper Moon Detective', '紙の月探偵', 'Ren Kurosawa', 'Ren Kurosawa', 2018, 'Hiatus', 'Manga', 61, 61, 8.4, ['Mystery', 'Supernatural'], ['Detective', 'Yokai'], 'Every case in this town is solved by midnight, because after midnight the witnesses turn back into paper.', 'Comick'),
  cat(5, 'Summer at Shiokaze Station', '潮風駅の夏', 'Nanami Sato', 'Nanami Sato', 2023, 'Ongoing', 'Manga', 34, 34, 8.9, ['Romance', 'Slice of Life'], ['Seaside', 'Coming of Age'], 'The last train leaves at 6:40. She keeps missing it, and the stationmaster keeps making tea.', 'MangaDex'),
  cat(6, 'Ashen Crown Regression', '잿빛 왕관의 회귀', 'Park Haneul', 'Studio Lark', 2020, 'Ongoing', 'Manhwa', 203, 150, 7.6, ['Action', 'Fantasy'], ['Regression', 'Royalty', 'Revenge'], 'Executed at the coronation, the crown prince wakes up ten years earlier with the executioner as his tutor.', 'Asura Scans'),
  cat(7, 'Clockwork Tea House', '機巧茶館', 'Lin Yue', 'Lin Yue', 2021, 'Completed', 'Manhua', 120, 12, 7.8, ['Fantasy', 'Romance'], ['Steampunk', 'Tea'], 'The automaton who serves tea in the old quarter has started remembering customers it never met.', 'Comick'),
  cat(8, 'Bluefin Boys', 'ブルーフィン・ボーイズ', 'Kenta Ishida', 'Kenta Ishida', 2017, 'Completed', 'Manga', 210, 0, 8.0, ['Sports', 'Comedy'], ['Swimming', 'Team'], 'A swim club with four members, one pool and a coach who cannot swim.', 'MangaDex'),
  cat(9, 'Grave Robber of the Seventh Hall', '第七殿の墓荒らし', 'Yuu Amano', 'Daichi Fujii', 2024, 'Ongoing', 'Manga', 22, 18, 8.1, ['Horror', 'Adventure'], ['Dungeon', 'Dark Fantasy'], 'The halls below the capital are full of dead heroes and their gear. Someone has to bring it back up.', 'Weeb Central'),
  cat(10, 'Snowfield Letters', '雪原の手紙', 'Aoi Mizuhara', 'Aoi Mizuhara', 2016, 'Completed', 'Manga', 48, 48, 9.1, ['Drama', 'Romance'], ['Letters', 'Historical'], 'A postman in the far north delivers one letter a year to a house that has been empty since the war.', 'MangaDex'),
  cat(11, 'Neon Shrine Maiden', 'ネオン巫女', 'Sora Hino', 'Sora Hino', 2022, 'Ongoing', 'Manga', 57, 20, 7.4, ['Sci-Fi', 'Supernatural', 'Action'], ['Cyberpunk', 'Shrine'], 'Gods moved into the city network. The shrine maiden now does her exorcisms with a soldering iron.', 'Comick'),
  cat(12, 'Under the Willow Gate', '柳门之下', 'Zhou Wen', 'Qing Studio', 2019, 'Cancelled', 'Manhua', 75, 75, 6.9, ['Historical', 'Martial Arts'], ['Wuxia', 'Sect'], 'The gatekeeper of a sect nobody joins anymore takes one last disciple.', 'Comick'),
]

export const seriesById = (id: number) => catalogue.find((s) => s.id === id) ?? catalogue[0]

export const baseSeriesDto = (e: CatalogueEntry, overrides: Partial<SeriesDto> = {}): SeriesDto => ({
  id: e.id, title: e.title, displayTitle: e.title, sortTitle: e.title.toLowerCase(), originalTitle: e.nativeTitle,
  altTitles: [], status: e.status, type: e.type.toLowerCase(), overview: e.synopsis, year: e.year, genres: e.genres,
  metadataTags: e.tags, contentRating: 'safe', tagIds: [], monitored: true, monitorNewItems: 'All', archivedAt: null,
  archivedByUserId: null, rootFolderId: 1, folderName: e.title, rootFolderPath: `/library/${e.title}`,
  coverUrl: cover(e.id), totalChapters: e.chapters, totalVolumes: null, authorStory: e.author, authorArt: e.artist,
  publisher: null, rating: null, mangaBakaId: e.mangaBakaId, aniListId: null, malId: null, kitsuId: null, links: [],
  numberingClash: null, added: daysAgo(30 + e.id * 9), wantedChapterCount: e.chapters, chapterFileCount: e.chapters,
  removedChapterCount: 0, readFileCleanup: 'Default', readFileCleanupActive: false, pageConversion: 'Default',
  knownChapterCount: e.chapters, queuedCount: 0, downloadingCount: 0, hasAnime: false, animeName: null,
  animeStart: null, animeEnd: null, readChapterCount: e.read, sourceMatchPending: false, importLinkPending: false,
  incognito: 'Off', notificationMode: 'Default', readingStatus: 'Reading', readingStatusAuto: false,
  upgradeProfileId: null, lastUpgradeScan: null, pendingProposalId: null, lockedFields: [], ...overrides,
})

export const setupStatus: SetupStatus = { completed: true }

export const uiSettings: UiSettings = {
  startPage: 'home',
  homeLayout: {
    enabled: true,
    sections: HOME_SECTIONS.map((key) => ({ key, enabled: true, hero: key in HOME_HERO_DEFAULTS ? HOME_HERO_DEFAULTS[key] : null, panels: null })),
  },
  seriesSections: { related: true, similar: true },
  titleLanguage: '', language: 'en',
  discoverLayout: { sections: DISCOVER_SECTIONS.map((key) => ({ key, enabled: true })) },
}

export const metadataSettings: MetadataSettings = {
  dumpPresent: true, dumpSizeBytes: 1_842_000_000, dumpRefreshedAt: '2026-10-12T03:00:00Z', dumpDownloadFailed: false,
}
export const healthIssues: HealthIssue[] = []
export const queueSummary: QueueSummaryDto = { active: 2, awaitingImport: 0, failed: 1 }

function titleFor(seed: string): string {
  const id = Number(seed)
  return Number.isInteger(id) && catalogue.some((s) => s.id === id) ? seriesById(id).title : seed
}

export const seriesLookupHandler = http.get(api('/series/lookup'), async () => {
  const res = await fetch(api('/series'))
  if (!res.ok) return new HttpResponse(await res.text(), { status: res.status, headers: { 'Content-Type': 'application/json' } })
  const list = (await res.json()) as SeriesDto[]
  return HttpResponse.json(list.map((s) => ({ id: s.id, mangaBakaId: s.mangaBakaId, coverUrl: s.coverUrl, archived: s.archivedAt != null })))
})

export const ratingSettings = {
  precision: 'whole',
  categories: ['story', 'characters', 'art', 'enjoyment', 'pacing', 'world', 'originality', 'ending'].map((key, i) => ({
    key, name: null, enabled: i < 4, weight: 1,
  })),
} satisfies RatingSettings

export const sharedHandlers = [
  seriesLookupHandler,
  ...['/bootstrap', '/home/bundle', '/library/bundle', '/recommendations/discover/browse', '/series/:id/page', '/series/:id/chapter-summary'].map((p) => emptyApi('get', p, 404)),
  http.get('/initialize.json', () =>
    HttpResponse.json({ apiRoot: '/api/v1', setupNeeded: false, signInCovers: false, oidc: { enabled: true, displayName: 'Authentik', localLoginRestricted: false } }),
  ),
  ...getRoutes({
    '/auth/me': adminMe, '/settings/ratings': ratingSettings, '/settings/shortcuts': { bindings: {} },
    '/settings/setup': setupStatus, '/settings/ui': uiSettings, '/settings/metadata': metadataSettings,
    '/system/health': healthIssues, '/queue/summary': queueSummary, '/inbox/unread-count': { count: 3 },
    '/requests/pendingcount': { count: 2 }, '/rootfolder/route': { rootFolderId: null, ruleId: null },
  }),
  putJson('/settings/ratings'),
  putJson('/settings/shortcuts'),
  http.put(api('/series/:id/rating/breakdown'), async ({ request }) => {
    const { scores } = (await request.json()) as { scores: Record<string, number> }
    return HttpResponse.json({ ratingBreakdown: Object.keys(scores).length ? scores : null })
  }),
  ...imageHandlers(titleFor),
]
