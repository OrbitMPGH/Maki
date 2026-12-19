import type { SourceInfo, TagOption } from '../../../src/api/hooks'
import type { UpgradeProfileDto } from '../../../src/api/upgrades'
import type { LibraryFilterSpec, RootFolder, SavedFilterDto, SeriesDto, TagDto } from '../../../src/api/types'
import { daysAgo, hoursAgo } from '../api'
import { baseSeriesDto, catalogue, type CatalogueEntry } from '../shared'

const sourceKey: Record<string, string> = { MangaDex: 'mangadex', 'Asura Scans': 'asura', Comick: 'comick', 'Weeb Central': 'weebcentral' }

export const rootFolders: RootFolder[] = [
  { id: 1, path: '/library/manga', freeSpace: 842_000_000_000, accessible: true },
  { id: 2, path: '/library/manhwa', freeSpace: 311_000_000_000, accessible: true },
  { id: 3, path: '/mnt/archive/old-shelf', freeSpace: null, accessible: false },
]

const tagDefs = [
  { id: 1, label: 'Favourites', color: 'red' }, { id: 2, label: 'To re-read', color: 'blue' },
  { id: 3, label: 'Comfort reads', color: 'teal' }, { id: 4, label: 'Waiting for volume', color: 'orange' },
  { id: 5, label: 'Shared with Sam', color: 'grape' }, { id: 6, label: 'Unused label', color: 'gray' },
]

const tagIdsBySeries: Record<number, number[]> = { 1: [1, 3], 2: [3], 3: [], 4: [2, 4], 5: [1, 3, 5], 6: [], 7: [4], 8: [], 9: [5], 10: [1, 2], 11: [], 12: [] }

interface Overrides {
  files: number; wanted?: number; monitored?: boolean; contentRating?: string | null; rating?: number | null
  queued?: number; downloading?: number; sources?: string[]; enabledSources?: string[]; profile?: number | null
  muted?: boolean; lastRead?: number | null; added: number
}

const overrides: Record<number, Overrides> = {
  1: { files: 140, monitored: true, contentRating: 'safe', rating: 9, queued: 2, lastRead: 1, added: 420 },
  2: { files: 96, monitored: false, contentRating: 'safe', rating: 8, lastRead: 40, added: 700 },
  3: { files: 70, wanted: 88, monitored: true, contentRating: 'suggestive', rating: null, downloading: 3, lastRead: 6, added: 220, profile: 1 },
  4: { files: 61, monitored: false, contentRating: 'safe', rating: 8, lastRead: 130, added: 900 },
  5: { files: 34, monitored: true, contentRating: 'safe', rating: 10, lastRead: 0, added: 150 },
  6: { files: 160, wanted: 203, monitored: true, contentRating: 'erotica', rating: 6, lastRead: 3, added: 380, muted: true },
  7: { files: 120, monitored: false, contentRating: 'safe', rating: null, lastRead: 200, added: 560 },
  8: { files: 210, monitored: false, contentRating: 'safe', rating: null, lastRead: null, added: 80, sources: [], enabledSources: [] },
  9: { files: 18, wanted: 22, monitored: true, contentRating: 'pornographic', rating: 7, lastRead: 2, added: 30, enabledSources: [] },
  10: { files: 48, monitored: false, contentRating: 'safe', rating: 10, lastRead: 90, added: 1200 },
  11: { files: 40, wanted: 57, monitored: true, contentRating: 'suggestive', rating: 6, lastRead: 12, added: 14, profile: 2 },
  12: { files: 75, monitored: false, contentRating: 'safe', rating: 5, lastRead: 300, added: 1500 },
  13: { files: 9, added: 0 },
  14: { files: 31, added: 9 },
}

function toSeries(e: CatalogueEntry): SeriesDto {
  const o = overrides[e.id]
  const key = sourceKey[e.source]
  const srcs = o.sources ?? [key, ...(e.id % 3 === 0 ? ['comick'] : [])].filter((s, i, all) => all.indexOf(s) === i)
  return baseSeriesDto(e, {
    originalTitle: e.nativeTitle || null, altTitles: e.nativeTitle ? [{ title: e.nativeTitle, language: 'ja' }] : [],
    altTitleNames: e.nativeTitle ? [e.nativeTitle] : [], contentRating: o.contentRating ?? 'safe',
    tagIds: tagIdsBySeries[e.id] ?? [], monitored: o.monitored ?? true, rootFolderId: e.type === 'Manga' ? 1 : 2,
    rootFolderPath: `/library/${e.type === 'Manga' ? 'manga' : 'manhwa'}/${e.title}`, rating: o.rating ?? null,
    added: daysAgo(o.added), wantedChapterCount: o.wanted ?? e.chapters, chapterFileCount: o.files,
    queuedCount: o.queued ?? 0, downloadingCount: o.downloading ?? 0, readChapterCount: Math.min(e.read, o.files),
    notificationMode: o.muted ? 'Muted' : 'Default', readingStatus: e.read > 0 ? 'Reading' : 'PlanToRead',
    sources: srcs, enabledSources: o.enabledSources ?? srcs, fileSources: srcs.slice(0, 1),
    lastReadAt: o.lastRead == null ? null : daysAgo(o.lastRead), lastDownloadedAt: o.files > 0 ? hoursAgo(e.id * 7) : null,
    newChapterCount: e.id % 3 === 1 ? Math.min(4, Math.max(0, o.files - e.read)) : 0,
    communityRating: Math.round(e.rating * 10) / 10, sizeOnDisk: o.files > 0 ? o.files * 31_457_280 : null,
    nextCheckAt: o.monitored === false || srcs.length === 0 ? null : hoursAgo(-e.id), upgradeProfileId: o.profile ?? null,
  })
}

const unrefreshed: SeriesDto = {
  ...toSeries({ ...catalogue[0], id: 13, title: 'untitled_import_0042', nativeTitle: '', mangaBakaId: 0 }),
  type: null, contentRating: null, overview: null, year: null, genres: [], metadataTags: [], mangaBakaId: null, coverUrl: null,
  totalChapters: null, wantedChapterCount: 0, knownChapterCount: 9, readChapterCount: null, monitored: false,
  sources: [], enabledSources: [], fileSources: ['import'], communityRating: null, lastReadAt: null, tagIds: [],
}

const longTitle: SeriesDto = {
  ...toSeries({ ...catalogue[5], id: 14, title: 'I Was Reincarnated as the Villainess Duchess Who Quietly Runs the Entire Northern Border Trade Guild', nativeTitle: '', status: 'Ongoing', chapters: 31, read: 4, mangaBakaId: 10014 }),
  tagIds: [4],
}

export const librarySeries: SeriesDto[] = [...catalogue.map(toSeries), unrefreshed, longTitle]

const archived = (id: number, patch: Partial<SeriesDto>): SeriesDto => ({
  ...toSeries(catalogue.find((e) => e.id === id)!), monitored: false, archivedAt: daysAgo(12 + id), archivedByUserId: 1, ...patch,
})

export const archivedLibrarySeries: SeriesDto[] = [
  archived(2, { rating: 8 }), archived(4, { rating: 9 }),
  archived(12, { rating: null, chapterFileCount: 0, removedChapterCount: 75, readChapterCount: 75 }),
]

export const librarySeriesWithArchived: SeriesDto[] = librarySeries.map((s) => archivedLibrarySeries.find((a) => a.id === s.id) ?? s)
export const libraryTags: TagDto[] = tagDefs.map((t) => ({ ...t, seriesCount: librarySeries.filter((s) => s.tagIds.includes(t.id)).length }))

export const sources: SourceInfo[] = [
  ['mangadex', 'MangaDex', 'https://mangadex.example'], ['asura', 'Asura Scans', 'https://asura.example'],
  ['comick', 'Comick', 'https://comick.example'], ['weebcentral', 'Weeb Central', 'https://weebcentral.example'],
].map(([name, displayName, baseUrl]) => ({
  name, displayName, baseUrl, needsFlareSolverr: false, supportsLanguageFilter: name === 'mangadex', supportedLanguages: ['en'], enabled: true,
}))

const tier = (t: UpgradeProfileDto['tiers'][number]['tier'], allowed = true, grouped = false) => ({ tier: t, allowed, grouped })

export const upgradeProfiles: UpgradeProfileDto[] = [
  {
    id: 1, name: 'Official first', description: 'Prefers official and volume releases, upgrades until the cutoff tier is met.',
    tiers: [tier('volume'), tier('official'), tier('scanlator'), tier('aggregator'), tier('unknown', false)],
    cutoff: 'official', upgradesEnabled: true, minScoreDelta: 5, maxTierScoreDrop: null, upgradeUntilScore: 0,
    formatScores: [], resolutionWeight: 0, compressionWeight: 0, pageTolerancePercent: 10, allowReplacingUnknown: true, version: 1, seriesCount: 1,
  },
  {
    id: 2, name: 'Whatever is fastest', description: null,
    tiers: [tier('aggregator', true, true), tier('scanlator', true, true), tier('official', true, true), tier('volume'), tier('unknown')],
    cutoff: 'aggregator', upgradesEnabled: false, minScoreDelta: 0, maxTierScoreDrop: null, upgradeUntilScore: 0,
    formatScores: [], resolutionWeight: 0, compressionWeight: 0, pageTolerancePercent: 10, allowReplacingUnknown: false, version: 1, seriesCount: 1,
  },
]

const baseSpec: LibraryFilterSpec = {
  readingStatuses: [], status: 'all', tagMatch: 'any', monitored: 'all', completeness: 'all', sort: 'added',
  genreMatch: 'any', metadataTagMatch: 'any', readMin: 0, readMax: 100, chapterMode: 'downloaded',
  sourceMatch: 'any', sourceState: 'all', fileSourceMatch: 'any',
}

export const savedFilters: SavedFilterDto[] = [
  { id: 1, name: 'Ongoing and behind', sortOrder: 0, isDefault: false, spec: { ...baseSpec, status: 'Ongoing', completeness: 'behind', sort: 'incomplete' } },
  { id: 2, name: 'Favourites', sortOrder: 1, isDefault: false, spec: { ...baseSpec, tagIds: [1], sort: 'title' } },
  { id: 3, name: 'Finished, never rated', sortOrder: 2, isDefault: false, spec: { ...baseSpec, status: 'Completed', ratingState: 'unrated' } },
]

const rTag = (name: string, path: string, count: number, hasSubtags = false): TagOption => ({ name, path, count, hasSubtags })
export const recommendationTags: TagOption[] = [
  rTag('Character Traits', '', 0, true), rTag('Stoic', 'Character Traits', 1840), rTag('Clumsy', 'Character Traits', 960),
  rTag('Genius', 'Character Traits', 2210, true), rTag('Child Prodigy', 'Character Traits > Genius', 310),
  rTag('Locations', '', 0, true), rTag('School', 'Locations', 5400, true), rTag('College', 'Locations > School', 820),
  rTag('Island', 'Locations', 410), rTag('Cooking', '', 1330), rTag('Time Loop', '', 540), rTag('Found Family', '', 1975),
]
