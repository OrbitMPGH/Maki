import type { HopLens, RabbitHole } from '../../../src/api/rabbitHole'
import { READER_COHORT_FEED } from '../../../src/api/hooks'
import type {
  BehaviourSeries, DiscoverPreset, DiscoverRail, HiddenContent, MangaBakaDetail, MangaReview,
  ReadingBehaviour, RecommendationDefaults, RecommendationIndexStatus, RecommendationItem,
  RecommendationsResult, ScoreShares, SearchDefaults, SeriesReviews, TagOption, TasteFacet,
  TasteGroup, TasteInsights, TasteMember, TasteProfile,
} from '../../../src/api/hooks'
import type { AnimeSignalEntry, AnimeSignalsData } from '../../../src/api/animeSignals'
import type { FeedbackActivity, FeedbackLabData, FeedbackState, SignalOverrideState } from '../../../src/api/recommendationFeedback'
import type { SeriesPreview } from '../../../src/api/preview'
import type { FollowedCreators } from '../../../src/api/following'
import { cover, daysAgo, hoursAgo } from '../api'
import { catalogue } from '../shared'

interface Seed {
  title: string
  native?: string
  genres: string[]
  tags: string[]
  author: string
  artist?: string
  type: 'Manga' | 'Manhwa' | 'Manhua'
  status: 'Ongoing' | 'Completed' | 'Hiatus' | 'Cancelled'
  year: number
  rating: number
  chapters: number
  blurb: string
}

const sd = (
  title: string, genres: string[], tags: string[], author: string,
  type: Seed['type'], status: Seed['status'], year: number, rating: number, chapters: number, blurb: string, artist?: string,
): Seed => (artist ? { title, genres, tags, author, artist, type, status, year, rating, chapters, blurb } : { title, genres, tags, author, type, status, year, rating, chapters, blurb })

const SEEDS: Seed[] = [
  sd('The Salt Cartographer', ['Adventure', 'Fantasy'], ['Travel', 'Found Family'], 'Mio Tachibana', 'Manga', 'Ongoing', 2023, 84, 61, 'A mapmaker charts a coastline that rearranges itself every tide, and sells the maps to the people who live on it.'),
  sd('Midnight Laundromat', ['Slice of Life', 'Supernatural'], ['Workplace', 'Ghosts'], 'Eri Kondo', 'Manga', 'Completed', 2020, 81, 88, 'The only shop open after midnight takes in clothes that belong to people who are no longer around.'),
  sd('Crown of Ash and Rain', ['Fantasy', 'Action'], ['Royalty', 'Revenge'], 'Han Yeojin', 'Manhwa', 'Ongoing', 2022, 79, 140, 'A disgraced duchess claws her way back through a court that has already buried her name.', 'Studio Moru'),
  sd('Seventh Seat Orchestra', ['Drama', 'Slice of Life'], ['Music', 'Rivals'], 'Kaede Morishita', 'Manga', 'Ongoing', 2021, 86, 97, 'Six chairs are filled. The seventh belongs to whoever can make the conductor stop counting.'),
  sd('Paper Lantern Express', ['Mystery', 'Adventure'], ['Train', 'Detective'], 'Ryo Nakagawa', 'Manga', 'Completed', 2017, 83, 54, 'Every car on the night train holds one more suspect than it has seats.'),
  sd('Tidewater Knights', ['Action', 'Fantasy'], ['Knights', 'Ocean'], 'Seo Daeun', 'Manhwa', 'Ongoing', 2024, 76, 38, 'The sea retreats once a decade. This time the order that guards the seabed is not ready.', 'Kim Harin'),
  sd('Hundred Day Garden', ['Slice of Life', 'Romance'], ['Gardening', 'Coming of Age'], 'Yui Hasegawa', 'Manga', 'Completed', 2019, 88, 36, 'She has a hundred days to bring a dead greenhouse back before the inspector returns.'),
  sd('Foxglove Protocol', ['Sci-Fi', 'Thriller'], ['Cyberpunk', 'Conspiracy'], 'Takumi Aoyama', 'Manga', 'Hiatus', 2018, 77, 72, 'A pharmacist in a flooded megacity finds a patch of medicine that no one admits to making.'),
  sd('Little Dragon Bakery', ['Comedy', 'Fantasy'], ['Cooking', 'Dragons'], 'Nina Fukuda', 'Manga', 'Ongoing', 2023, 80, 49, 'The dragon in the basement does not breathe fire. It proofs dough.'),
  sd('Ink Tide Academy', ['School Life', 'Supernatural'], ['Magic', 'Rivals'], 'Zhang Rui', 'Manhua', 'Ongoing', 2022, 74, 180, 'Calligraphy students whose strokes come alive have to learn which characters not to write.'),
  sd('Lighthouse Without a Sea', ['Drama', 'Mystery'], ['Small Town', 'Letters'], 'Haruka Ono', 'Manga', 'Completed', 2015, 90, 42, 'The keeper tends the lamp every night in a town the water left behind forty years ago.'),
  sd("Reborn as the Villain's Accountant", ['Fantasy', 'Comedy'], ['Regression', 'Workplace'], 'Lee Soyun', 'Manhwa', 'Ongoing', 2024, 72, 66, 'The dark lord is magnificent at conquest and terrible at bookkeeping. Someone has to fix that.', 'Studio Lark'),
  sd('Orchard of Small Gods', ['Fantasy', 'Slice of Life'], ['Folklore', 'Seasons'], 'Aoi Shirakawa', 'Manga', 'Ongoing', 2021, 85, 74, 'Each tree in the old orchard has a god small enough to fit in a teacup, and most of them are in a mood.'),
  sd('Cold Open', ['Drama', 'Comedy'], ['Showbiz', 'Workplace'], 'Mina Park', 'Manhwa', 'Completed', 2020, 78, 110, 'The night shift of a failing radio drama keeps writing itself into the script.'),
  sd('Glass Harbor Nocturne', ['Mystery', 'Romance'], ['Detective', 'Seaside'], 'Rei Takahashi', 'Manga', 'Ongoing', 2025, 82, 14, 'A harbour pianist and a customs inspector are the only ones awake when the cargo goes missing.'),
  sd('Eleven Thousand Steps', ['Adventure', 'Drama'], ['Pilgrimage', 'Mountains'], 'Sun Mei', 'Manhua', 'Completed', 2016, 87, 92, 'The monastery is at the top of the mountain, and the climb takes exactly as long as you are sorry.'),
  sd('Cinder Class Heroes', ['Action', 'School Life'], ['Rivals', 'Superpowers'], 'Daichi Mori', 'Manga', 'Ongoing', 2022, 73, 126, 'The hero course only ever had one empty seat, and the transfer student is sitting in it.'),
  sd('The Quiet Switchboard', ['Mystery', 'Supernatural'], ['Ghosts', 'Historical'], 'Miyu Arai', 'Manga', 'Cancelled', 2014, 75, 29, 'Operators at the last manual exchange keep connecting calls to numbers that were disconnected decades ago.'),
  sd('Spice Road Apprentice', ['Adventure', 'Comedy'], ['Cooking', 'Travel'], 'Omar Haddad', 'Manga', 'Ongoing', 2023, 79, 52, 'A cook who cannot taste anything signs on with a caravan of people who can taste far too much.', 'Lila Voss'),
  sd('Moonlit Debt Collector', ['Supernatural', 'Action'], ['Yokai', 'Dark Fantasy'], 'Ken Ishikawa', 'Manga', 'Ongoing', 2024, 80, 31, 'The ledger lists every favour a spirit ever owed, and he is the only one who can read it.'),
  sd('Rooftop Radio Club', ['Slice of Life', 'Comedy'], ['School', 'Music'], 'Saki Nomura', 'Manga', 'Completed', 2018, 82, 58, 'Three students broadcast from the school roof to a town that mostly cannot hear them.'),
  sd('Wolfsbane Court', ['Fantasy', 'Romance'], ['Royalty', 'Werewolves'], 'Cho Eunji', 'Manhwa', 'Ongoing', 2023, 77, 105, 'A betrothal between two rival packs is held together by a hostage nobody told the truth.', 'Studio Moru'),
  sd('Tenth Floor Detective Agency', ['Mystery', 'Comedy'], ['Detective', 'Workplace'], 'Goro Yamashita', 'Manga', 'Ongoing', 2020, 81, 102, 'The elevator only stops at ten when there is a case. Business has been very good.'),
  sd('A Kingdom of Thirty Chairs', ['Drama', 'Historical'], ['Politics', 'Royalty'], 'Liang Chen', 'Manhua', 'Completed', 2019, 85, 150, 'Thirty councillors, one throne, and a regent who has to outlive all of them.'),
  sd('Static Between Stars', ['Sci-Fi', 'Drama'], ['Space', 'Letters'], 'Noa Berg', 'Manga', 'Ongoing', 2025, 83, 18, 'The relay station receives one transmission a year. This year it is addressed to her.'),
  sd('Winter Cram School', ['School Life', 'Drama'], ['Exams', 'Rivals'], 'Yuka Sasaki', 'Manga', 'Completed', 2016, 79, 66, 'Forty students, one seat at the top university, and a snowstorm that closes the roads.'),
  sd('The Bell Ringer of Low Town', ['Fantasy', 'Mystery'], ['Dark Fantasy', 'Small Town'], 'Fang Jun', 'Manhua', 'Ongoing', 2021, 76, 158, 'The bells ring for the dead before they die. Lately they have been ringing for the wrong people.'),
  sd('Aquarium After Hours', ['Romance', 'Slice of Life'], ['Seaside', 'Workplace'], 'Hina Kuroda', 'Manga', 'Ongoing', 2024, 84, 27, 'The night cleaner and the aquarist share a shift change, a bench, and nothing else, for now.'),
  sd('Rustwind Rangers', ['Action', 'Sci-Fi'], ['Mecha', 'Post-Apocalyptic'], 'Jae Hoon', 'Manhwa', 'Hiatus', 2019, 71, 120, 'Four rangers patrol a desert of scrap with one working machine between them.', 'Kang Min'),
  sd('The Long Intermission', ['Drama', 'Comedy'], ['Showbiz', 'Found Family'], 'Asuka Maeda', 'Manga', 'Completed', 2017, 80, 80, 'A theatre company keeps the curtain down for one more act while the rest of the world waits.'),
  sd('A Very Long Title That Keeps Going Past Any Reasonable Cover Width, Volume the Complete Chronicle', ['Fantasy', 'Adventure', 'Comedy', 'Drama'], ['Travel', 'Found Family', 'Magic', 'Folklore', 'Seasons'], 'Takahiro Nishimura-Whitfield', 'Manga', 'Ongoing', 2022, 69, 33, 'Included to check how a title of absurd length and a card with many tags holds its shape.'),
]

const BASE_ID = 30000

const recCard = (
  providerId: string, title: string, art: string, year: number, description: string, status: string,
  rating: number, totalChapters: number, matchedGenres: string[], matchedTags: string[],
  overrides: Partial<RecommendationItem>,
): RecommendationItem => ({
  providerId, title, coverUrl: art, thumbUrl: art, thumbUrlHiDpi: art, year, description, status,
  rating, totalChapters, matchedGenres, matchedTags, authorMatch: false,
  relationKind: null, relatedToTitle: null, becauseOfTitle: null, ...overrides,
})

export function catalogueItem(n: number, overrides: Partial<RecommendationItem> = {}): RecommendationItem {
  const s = SEEDS[n % SEEDS.length]
  return recCard(String(BASE_ID + (n % SEEDS.length)), s.title, cover(s.title), s.year, s.blurb, s.status, s.rating, s.chapters, s.genres, s.tags.slice(0, 3), overrides)
}

export function ownedItem(seriesId: number, overrides: Partial<RecommendationItem> = {}): RecommendationItem {
  const e = catalogue.find((c) => c.id === seriesId) ?? catalogue[0]
  return recCard(String(e.mangaBakaId), e.title, cover(e.id), e.year, e.synopsis, e.status, Math.round(e.rating * 10), e.chapters, e.genres, e.tags, overrides)
}

const items = (from: number, count: number) => Array.from({ length: count }, (_, i) => catalogueItem(from + i))
const rail = (key: string, title: string, feed: string, list: RecommendationItem[], extra: Partial<DiscoverRail> = {}): DiscoverRail => ({
  key, title, feed, genre: null, items: list, subtitle: null, ...extra,
})

export const trendingRail = rail('trending', 'Trending this week', 'Trending',
  [...items(0, 5), ownedItem(5), ...items(5, 14)].map((item, i) => ({ ...item, climb: 420 - i * 23 })),
)

export const catalogueRails: DiscoverRail[] = [
  rail('popular', 'Most popular', 'Popular', [ownedItem(10), ...items(8, 16), ownedItem(2), ...items(0, 4)]),
  rail('top-rated', 'Top rated', 'TopRated', items(10, 20)),
  rail('new', 'Newly released', 'New', items(14, 18)),
  rail('manhwa', 'Manhwa', 'Manhwa', items(2, 16)),
  rail('manhua', 'Manhua', 'Manhua', items(9, 12)),
]

export const discoverRails: DiscoverRail[] = [trendingRail, ...catalogueRails]
const SEED_IDS = [1, 6, 5].map((id) => catalogue.find((c) => c.id === id)!.mangaBakaId)
const because = (idx: number, extra: Partial<RecommendationItem> = {}) => ({
  becauseOfTitle: catalogue[idx].title, becauseOfId: String(catalogue[idx].mangaBakaId), ...extra,
})

export const recentRail: DiscoverRail = rail('recent', 'Because of what you read lately', 'Recent', [
  catalogueItem(0, because(0)),
  catalogueItem(12, because(0, { coRead: true, coReadWithTitle: catalogue[5].title, coReadWithId: String(catalogue[5].mangaBakaId) })),
  catalogueItem(3, because(5, { authorMatch: true })),
  catalogueItem(6, because(4, { tasteMatch: true })),
  catalogueItem(14, { relationKind: 'Sequel', relatedToTitle: catalogue[4].title, relatedToId: String(catalogue[4].mangaBakaId) }),
  catalogueItem(20, because(0)), catalogueItem(1), catalogueItem(22), catalogueItem(17),
], { seedIds: SEED_IDS, subtitle: `Because you read ${catalogue[0].title}, ${catalogue[5].title} and 1 more` })

export const sideInterestRails: DiscoverRail[] = [
  rail('side-cooking', 'A taste for cooking stories', 'SideInterest', [8, 19, 1, 13].map((n) => catalogueItem(n)), { seedIds: [catalogue[1].mangaBakaId], filters: { tags: ['Cooking'] } }),
  rail('side-mystery', 'Mysteries with a supernatural edge', 'SideInterest', [4, 17, 14, 23, 20].map((n) => catalogueItem(n)), { seedIds: [catalogue[3].mangaBakaId], filters: { genres: ['Mystery'] } }),
]

const cohortItems = [10, 16, 24, 6, 25, 15].map((n) => catalogueItem(n))

export const cohortRail: DiscoverRail = rail('cohort', 'Readers like you also finished', READER_COHORT_FEED, cohortItems, {
  groups: [
    { key: 3, weight: 0.6, seedIds: [], shared: 9, members: [0, 2, 4].map((i, n) => ({ id: cohortItems[i].providerId, share: 0.42 - n * 0.06 })) },
    { key: 7, weight: 0.4, seedIds: [], shared: 5, members: [1, 3, 5].map((i, n) => ({ id: cohortItems[i].providerId, share: 0.31 - n * 0.05 })) },
  ],
})

const GENRES = ['Action', 'Adventure', 'Comedy', 'Drama', 'Fantasy', 'Mystery', 'Romance', 'Sci-Fi', 'Slice of Life', 'Supernatural']
export const genreRails: DiscoverRail[] = GENRES.map((g, i) =>
  rail(`genre-${g.toLowerCase().replace(/\s+/g, '-')}`, `Popular in ${g}`, 'Popular', items(i * 2, 12), { genre: g }),
)

export const followedCreators: FollowedCreators = {
  creators: [{ name: 'Aoi Mizuhara', role: 'author' }, { name: 'Studio Lark', role: 'studio' }, { name: 'Mio Tachibana' }],
}
export const followingItems: RecommendationItem[] = [0, 11, 2, 18, 14].map((n) => catalogueItem(n))

const detailExtras: Record<string, Partial<MangaBakaDetail>> = {}
const detailTag = (name: string, i: number) => ({ name, weight: i === 0 ? 'core' : 'defining', description: null, isSpoiler: false })

export function detailFor(providerId: string): MangaBakaDetail {
  const owned = catalogue.find((c) => String(c.mangaBakaId) === providerId)
  const seedIndex = Number(providerId) - BASE_ID
  const s = SEEDS[seedIndex] ?? SEEDS[0]
  const common = { romanizedTitle: null, contentRating: 'safe', hasAnime: false, animeStart: null, animeEnd: null, readerHint: null, animeResume: null }
  const base: MangaBakaDetail = owned
    ? {
        ...common, providerId, title: owned.title, nativeTitle: owned.nativeTitle, altTitles: [],
        description: owned.synopsis, coverUrl: cover(owned.id), year: owned.year, type: owned.type.toLowerCase(),
        status: owned.status, rating: Math.round(owned.rating * 10),
        sourceRatings: [{ source: 'MyAnimeList', rating: Math.round(owned.rating * 10) - 2 }],
        totalChapters: owned.chapters, finalVolume: owned.status === 'Completed' ? Math.ceil(owned.chapters / 9) : null,
        authors: [owned.author], artists: owned.artist === owned.author ? [] : [owned.artist],
        publishers: ['Hoshimori Press'], genres: owned.genres, tags: owned.tags.map(detailTag),
        links: [{ site: 'mangabaka', url: `https://mangabaka.example/series/${providerId}` }],
        malId: null, aniListId: null, kitsuId: null,
      }
    : {
        ...common, providerId, title: s.title, nativeTitle: null, altTitles: [{ title: `${s.title} (Alternate)`, language: 'en' }],
        description: `${s.blurb}\n\nThe catalogue entry runs a little longer than the card blurb, so the synopsis block has more than a single line to show and the Show more control has something to fold away.`,
        coverUrl: cover(s.title), year: s.year, type: s.type.toLowerCase(), status: s.status, rating: s.rating,
        sourceRatings: [{ source: 'MyAnimeList', rating: s.rating - 3 }, { source: 'AniList', rating: s.rating + 1 }],
        totalChapters: s.chapters, finalVolume: s.status === 'Completed' ? Math.ceil(s.chapters / 9) : null,
        authors: [s.author], artists: s.artist ? [s.artist] : [], publishers: ['Hoshimori Press', 'Lantern Comics'], genres: s.genres,
        tags: [...s.tags.map(detailTag), { name: 'Unreliable Narrator', weight: 'recurrent', description: 'The viewpoint character gets key facts wrong.', isSpoiler: true }, { name: 'Slow Burn', weight: 'incidental', description: null, isSpoiler: false }],
        links: [{ site: 'mangabaka', url: `https://mangabaka.example/series/${providerId}` }, { site: 'myanimelist', url: 'https://myanimelist.example/manga/1' }],
        malId: 5000 + seedIndex, aniListId: 7000 + seedIndex, kitsuId: 9000 + seedIndex,
      }
  return { ...base, scoreStanding: standingFor(base.type, base.rating), ...detailExtras[providerId] }
}

const POPULAR_MANGA_HISTOGRAM = [158, 826, 3997, 8742, 6856, 2296, 512, 63, 3, 0]

export function standingFor(type: string | null, rating: number | null): MangaBakaDetail['scoreStanding'] {
  if (rating == null) return null
  const total = POPULAR_MANGA_HISTOGRAM.reduce((a, b) => a + b, 0)
  const bin = Math.min(9, Math.max(0, Math.floor((rating - 50) / 5)))
  const below = POPULAR_MANGA_HISTOGRAM.slice(0, bin).reduce((a, b) => a + b, 0)
  const within = rating < 50 ? 0 : (POPULAR_MANGA_HISTOGRAM[bin] * ((rating - 50) % 5)) / 5
  const group = type && ['manga', 'manhwa', 'manhua', 'other'].includes(type) ? type : 'all'
  return { group, groupSize: total, percentile: (100 * (below + within)) / total, histogram: POPULAR_MANGA_HISTOGRAM }
}

export const ANIME_PROVIDER_ID = String(BASE_ID + 6)
export const HINT_PROVIDER_ID = String(BASE_ID + 3)
export const NO_REVIEWS_PROVIDER_ID = String(BASE_ID + 10)
export const NO_SYNOPSIS_PROVIDER_ID = String(BASE_ID + 14)

detailExtras[ANIME_PROVIDER_ID] = {
  hasAnime: true, animeStart: 'Vol 1, Chap 1 (S1)', animeEnd: 'Vol 4, Chap 22 (S1) / Vol 5, Chap 31 (Film)',
  animeResume: { animeTitle: 'Hundred Day Garden (TV)', services: ['AniList', 'MyAnimeList'], score: 8.4, basis: 'allSeasons', coveredTo: 22, resumeAt: 23, coveredLabel: 'Ch. 22', nextLabel: 'Ch. 23', nextFrom: 23, nextTo: 36, inLibrarySeriesId: null },
}
detailExtras[HINT_PROVIDER_ID] = { readerHint: { score: 91, baseline: 84, readers: 412 } }
detailExtras[NO_SYNOPSIS_PROVIDER_ID] = { description: null, tags: [], authors: [], artists: [], publishers: [], links: [], sourceRatings: [], malId: null, aniListId: null, kitsuId: null }

export const reviews: MangaReview[] = [
  { source: 'myanimelist', author: 'quietpageturner', score: 9, tags: ['Recommended'], date: daysAgo(40), url: 'https://myanimelist.example/review/1', title: null, likes: null, text: 'The pacing is unhurried but it never wastes a chapter. By the halfway mark every side character has earned a scene, and the ending lands because of them.\n\nThe art is clean and the panel flow is easy to follow, even in the busy sequences.' },
  { source: 'anilist', author: 'lanternlit', score: 8.5, tags: [], date: daysAgo(60), url: 'https://anilist.example/review/7', title: 'A slow burn that earns its ending', likes: 214, text: 'It takes four volumes to show its hand, and every one of them matters once it does. The quiet chapters are the reason the loud ones hit.' },
  { source: 'myanimelist', author: 'nightowl_reads', score: 7, tags: ['Mixed feelings'], date: daysAgo(120), url: null, title: null, likes: null, text: 'Lovely first third, then a long stretch that circles the same ideas. I stayed for the last arc and was glad I did.' },
  { source: 'anilist', author: 'mapmaker99', score: 10, tags: [], date: daysAgo(9), url: 'https://anilist.example/review/3', title: 'Read it', likes: 1, text: 'Short and to the point: read it.' },
]

export const quickTakes: MangaReview[] = [
  { source: 'kitsu', author: 'Josh', score: 10, tags: [], date: daysAgo(300), url: null, title: null, likes: 98, text: 'A well-crafted story of quiet grief. Not as painful, however, as waiting for the next volume.' },
  { source: 'kitsu', author: 'Reposer', score: null, tags: [], date: daysAgo(420), url: null, title: null, likes: 12, text: 'Comfort reading with teeth.' },
]

export const seriesReviews: SeriesReviews = { reviews, quickTakes, unavailable: [] }

const SHARE_ANCHORS: [number, number][] = [[0, 100], [50, 99], [60, 97], [65, 90], [70, 66], [75, 31.5], [80, 8], [85, 1], [90, 0.2], [100, 0]]
export const scoreShares = {
  groupSize: 32000,
  atOrAbove: Array.from({ length: 101 }, (_, point) => {
    const upper = SHARE_ANCHORS.findIndex(([at]) => at >= point)
    const [x1, y1] = SHARE_ANCHORS[upper]
    if (x1 === point || upper === 0) return y1
    const [x0, y0] = SHARE_ANCHORS[upper - 1]
    return y0 + ((y1 - y0) * (point - x0)) / (x1 - x0)
  }),
} satisfies ScoreShares

const tagOpt = (name: string, path: string, count: number, hasSubtags = false): TagOption => ({ name, path, count, hasSubtags })
export const tagOptions: TagOption[] = [
  tagOpt('Found Family', '', 812), tagOpt('School', 'Locations', 2210, true), tagOpt('College', 'Locations > School', 310),
  tagOpt('Workplace', 'Locations', 640), tagOpt('Cooking', 'Themes', 930), tagOpt('Music', 'Themes', 760),
  tagOpt('Detective', 'Themes', 540), tagOpt('Royalty', 'Themes', 480), tagOpt('Regression', 'Plot', 420),
  tagOpt('Revenge', 'Plot', 390), tagOpt('Time Loop', 'Plot', 160), tagOpt('Travel', 'Themes', 700),
  tagOpt('Magic', 'Themes', 1900, true), tagOpt('Folklore', 'Themes', 280), tagOpt('Rivals', 'Relationships', 1100),
  tagOpt('Yokai', 'Themes', 240), tagOpt('Cyberpunk', 'Setting', 180), tagOpt('Seaside', 'Locations', 150),
  tagOpt('Coming of Age', 'Themes', 1200), tagOpt('Mecha', 'Themes', 330), tagOpt('Romance', 'Themes', 19715),
  tagOpt('Magical Girl', 'Themes > Magic', 294), tagOpt('Magic School', 'Themes > Magic', 187), tagOpt('Gore', 'Content', 412),
]

export const tagLevels = (name: string) =>
  name.toLowerCase() === 'romance' ? { any: 19715, defining: 13657, core: 8 } : { any: 581, defining: 332, core: 148 }

export const hiddenContent: HiddenContent = { terms: [{ kind: 'tag', name: 'Gore' }, { kind: 'genre', name: 'Horror' }] }

export const searchDefaults: SearchDefaults = {
  yearMin: null, yearMax: null, types: null, statuses: null, genres: null, tags: null,
  minChapters: null, maxChapters: null, minRating: null, contentRatings: null, rules: null, credits: null,
}

export const emptyRecommendationDefaults: RecommendationDefaults = { obscurity: 0, diversity: 0 }
export const savedRecommendationDefaults: RecommendationDefaults = {
  seeds: [{ id: catalogue[0].mangaBakaId, title: catalogue[0].title }],
  yearMin: 2015, types: ['manga'], minRating: 70, obscurity: 0.5, diversity: 0.3,
}

export const presets: DiscoverPreset[] = [
  { id: 1, name: 'Short and finished', spec: { statuses: ['completed'], maxChapters: 60 }, sortOrder: 0 },
  { id: 2, name: 'Cozy slice of life', spec: { genres: ['Slice of Life'], minRating: 75 }, sortOrder: 1 },
]

export const recommendedPicks: RecommendationItem[] = [
  catalogueItem(0, { relationKind: 'Sequel', relatedToTitle: catalogue[4].title, relatedToId: String(catalogue[4].mangaBakaId) }),
  catalogueItem(3, { relationKind: 'Spin-off', relatedToTitle: catalogue[1].title, relatedToId: String(catalogue[1].mangaBakaId) }),
  catalogueItem(6, { relationKind: 'Side story', relatedToTitle: catalogue[2].title, relatedToId: String(catalogue[2].mangaBakaId) }),
  catalogueItem(10, { tasteMatch: true }), catalogueItem(12, { authorMatch: true }),
  catalogueItem(14, { coRead: true, coReadWithTitle: catalogue[1].title, coReadWithId: String(catalogue[1].mangaBakaId) }),
  ownedItem(9), catalogueItem(18, because(2)), catalogueItem(21), catalogueItem(24), catalogueItem(26), catalogueItem(28),
]

export function recommendationsPage(page: number): RecommendationsResult {
  return {
    related: page === 0 ? recommendedPicks.slice(0, 3) : [],
    similar: page === 0 ? recommendedPicks.slice(3, 9) : recommendedPicks.slice(9),
    generatedAt: hoursAgo(2), page, hasMore: page === 0, poolVersion: 'story-pool',
    totalSimilar: recommendedPicks.length - 3,
  }
}

const member = (id: number): TasteMember => ({ seriesId: id, title: catalogue[id - 1].title, coverUrl: cover(id), mangaBakaId: 9000 + id })
const facet = (name: string, weight: number, share: number, support: number, overIndexShelf: number | null, overIndexCatalogue: number | null): TasteFacet => ({
  name, weight, share, support, overIndexShelf, overIndexCatalogue,
})

export const tasteProfile: TasteProfile = {
  creators: [facet('Aoi Mizuhara', 21, 0.18, 2, 1.8, 2.4), facet('Nanami Sato', 12, 0.1, 1, 1.2, 1.6), facet('Ren Kurosawa', 9, 0.08, 1, 1.1, null)],
  genres: [
    facet('Fantasy', 42, 0.24, 5, 1.4, 1.7), facet('Drama', 31, 0.18, 4, 1.2, 1.3), facet('Slice of Life', 26, 0.15, 3, 1.1, 1.0),
    facet('Mystery', 18, 0.1, 2, 1.5, 2.2), facet('Action', 14, 0.08, 3, 0.8, 0.9), facet('Romance', 12, 0.07, 2, 1.0, 1.1),
  ],
  tags: [
    facet('Found Family', 20, 0.12, 3, 2.1, 3.4), facet('Travel', 14, 0.09, 2, 1.6, 1.9),
    facet('Workplace', 12, 0.08, 2, 1.0, 0.9), facet('Detective', 9, 0.06, 1, 1.3, 1.8), facet('Cooking', 8, 0.05, 1, 1.0, 1.2),
  ],
  types: [facet('Manga', 80, 0.7, 8, 1.0, 1.1), facet('Manhwa', 24, 0.21, 2, 0.9, 0.8), facet('Manhua', 8, 0.09, 2, 1.0, 1.0)],
  years: [{ year: 2016, weight: 8, share: 0.07 }, { year: 2019, weight: 20, share: 0.18 }, { year: 2021, weight: 34, share: 0.3 }, { year: 2023, weight: 30, share: 0.26 }, { year: 2024, weight: 22, share: 0.19 }],
  seriesCount: 10, libraryCount: 12, catalogueBaselineAvailable: true, catalogueBaselineSource: 'readers', generatedAt: hoursAgo(3),
  underRead: [{ name: 'Cooking', isGenre: false, owned: 6, read: 1, ratio: 0.2, unread: 5, examples: [3, 4, 9].map((id) => ({ seriesId: id, title: catalogue[id - 1].title, coverUrl: cover(id) })) }],
  popularity: {
    read: [0.2, 0.3, 0.3, 0.2], shelf: [0.4, 0.3, 0.2, 0.1], readRanked: 10, shelfRanked: 12,
    deepCuts: [11, 6].map((id, i) => ({ seriesId: id, title: catalogue[id - 1].title, coverUrl: cover(id), rank: 24000 - i * 9000 })),
  },
}

export const tasteProfileEmpty: TasteProfile = {
  ...tasteProfile, creators: [], genres: [], tags: [], types: [], years: [],
  seriesCount: 0, libraryCount: 0, catalogueBaselineAvailable: false, catalogueBaselineSource: null, underRead: null, popularity: null,
}

const group = (label: string, tags: string[], ids: number[], size: number, picks: number[]): TasteGroup => ({
  label, tags, size, share: size / 12, coherence: 0.62,
  examples: ids.map(member), seedIds: ids.map((id) => catalogue[id - 1].mangaBakaId), picks: picks.map((n) => catalogueItem(n)),
})

export const tasteInsights: TasteInsights = {
  groups: [
    group('Found Family + Travel', ['Found Family', 'Travel'], [1, 10, 5], 4, [0, 19, 16, 12, 7]),
    group('Workplace + Comedy', ['Workplace', 'Comedy'], [2, 8], 3, [8, 23, 14, 1]),
    group('Regression + Royalty', ['Regression', 'Royalty'], [6, 3], 3, [2, 11, 21, 25]),
  ],
  groupsUnavailable: null, oddOneOut: member(11), oddOneOutSimilarity: 0.31,
  drift: [
    { bucket: '2025-Q1', seriesCount: 3, similarityToStart: 1, similarityToPrevious: 1, distinctiveTags: ['Found Family', 'Travel'], example: member(1), examples: [1, 3, 4].map(member) },
    { bucket: '2025-Q3', seriesCount: 4, similarityToStart: 0.82, similarityToPrevious: 0.82, distinctiveTags: ['Workplace', 'Cooking'], example: member(2), examples: [2, 7, 8, 9].map(member) },
    { bucket: '2026-Q1', seriesCount: 5, similarityToStart: 0.64, similarityToPrevious: 0.77, distinctiveTags: ['Regression', 'Royalty'], example: member(6), examples: [6, 10, 12, 1, 2].map(member) },
    { bucket: '2026-Q3', seriesCount: 3, similarityToStart: 0.51, similarityToPrevious: 0.8, distinctiveTags: ['Seaside', 'Coming of Age'], example: member(5), examples: [5, 11, 4].map(member) },
  ],
  driftUnavailable: null, covered: 10, total: 12, unavailable: null, generatedAt: hoursAgo(3),
  shelfPicks: [4, 9, 3, 12].map((id, i) => ({
    seriesId: id, title: catalogue[id - 1].title, coverUrl: cover(id), mangaBakaId: 9000 + id,
    fit: 1 - i * 0.2, reason: i === 0 ? 'Found Family' : i === 1 ? 'Travel' : null, reasonCount: i < 2 ? 4 : 0,
    fromRecommendation: i === 2, onHold: i === 1, resumeAt: i === 1 ? 12 : null, ready: i !== 3, nextChapterId: i === 0 ? 401 : null,
  })),
  sideLanes: [
    { type: 'manhwa', bucket: 'action', read: 3, owned: 5, examples: [6, 3, 10].map(member), seedIds: [9006, 9003] },
    { type: 'manga', bucket: 'romance', read: 3, owned: 4, examples: [2, 8, 5].map(member), seedIds: [9002, 9008] },
  ],
}

export const tasteInsightsUnavailable: TasteInsights = {
  ...tasteInsights, groups: [], groupsUnavailable: 'The embedding index is not built yet, so groups cannot be computed.',
  oddOneOut: null, oddOneOutSimilarity: null, drift: [], driftUnavailable: 'Drift needs the embedding index.',
  unavailable: 'The embedding index is not built yet, so there is nothing to compare.', shelfPicks: null, sideLanes: null,
}

const behaviourSeries = (id: number, value: string, measure: number): BehaviourSeries => ({
  seriesId: id, title: catalogue[id - 1].title, coverUrl: cover(id), value, measure,
})

export const readingBehaviour: ReadingBehaviour = {
  seriesStarted: 11, seriesFinished: 5, finishRate: 0.45, medianStopPoint: 0.38, medianSecondsPerChapter: 410,
  timedChapters: 640, chaptersRead: 1124, readingDays: 212, medianChaptersPerReadingDay: 5, biggestDayCount: 63, biggestDay: '2026-03-14',
  savoured: [behaviourSeries(10, '14 min per chapter', 840), behaviourSeries(5, '11 min per chapter', 660)],
  devoured: [behaviourSeries(2, '3 min per chapter', 180), behaviourSeries(8, '4 min per chapter', 240)],
  abandoned: [behaviourSeries(7, 'stopped at 10%', 0.1), behaviourSeries(12, 'stopped at 22%', 0.22)],
  stopPointHistogram: [3, 2, 1, 1, 0, 1, 0, 1, 0, 2], generatedAt: hoursAgo(3),
  length: { finished: 48, stalled: 160, finishedCount: 5, stalledCount: 3 },
  binge: {
    series: 9, binged: 6,
    examples: [
      { seriesId: 2, title: catalogue[1].title, coverUrl: cover(2), chapters: 28, activeDays: 2, spanDays: 2, perDay: [20, 8] },
      { seriesId: 8, title: catalogue[7].title, coverUrl: cover(8), chapters: 12, activeDays: 1, spanDays: 1, perDay: [12] },
      { seriesId: 10, title: catalogue[9].title, coverUrl: cover(10), chapters: 64, activeDays: 50, spanDays: 210, perDay: Array.from({ length: 50 }, (_, i) => 1 + (i % 3)) },
    ],
  },
  paceByFormat: [
    { format: 'paged', medianSeconds: 360, timedChapters: 520, savoured: [behaviourSeries(10, '14 min per chapter', 840)], devoured: [behaviourSeries(2, '3 min per chapter', 180)] },
    { format: 'strip', medianSeconds: 480, timedChapters: 120, savoured: [behaviourSeries(5, '11 min per chapter', 660)], devoured: [behaviourSeries(8, '4 min per chapter', 240)] },
  ],
}

export const readingBehaviourEmpty: ReadingBehaviour = {
  ...readingBehaviour, seriesStarted: 0, seriesFinished: 0, finishRate: null, medianStopPoint: null,
  medianSecondsPerChapter: null, timedChapters: 0, chaptersRead: 0, readingDays: 0,
  medianChaptersPerReadingDay: null, biggestDayCount: null, biggestDay: null,
  savoured: [], devoured: [], abandoned: [], stopPointHistogram: [], length: null, binge: null, paceByFormat: null,
}

const seedFeedback = (idx: number, partial: Partial<FeedbackState>): FeedbackState => ({
  mangaBakaId: BASE_ID + idx, suppression: 'none', exposure: [], dismissedUntilUtc: null, revision: 1,
  title: SEEDS[idx].title, sentiment: 'none', coverUrl: cover(SEEDS[idx].title), genres: SEEDS[idx].genres,
  updatedAtUtc: hoursAgo(5), ...partial,
})

export const feedbackStates: FeedbackState[] = [
  seedFeedback(1, { sentiment: 'liked', updatedAtUtc: hoursAgo(2) }),
  seedFeedback(7, { sentiment: 'disliked', suppression: 'hidden', updatedAtUtc: hoursAgo(20) }),
  seedFeedback(17, { suppression: 'dismissed', dismissedUntilUtc: daysAgo(-24), updatedAtUtc: daysAgo(6) }),
  seedFeedback(4, { exposure: ['anime'], updatedAtUtc: daysAgo(12) }),
]

const activity = (id: number, idx: number, action: string, when: string, queueEffect: string, tasteEffect: string): FeedbackActivity => ({
  id, mangaBakaId: BASE_ID + idx, title: SEEDS[idx].title, action, occurredAtUtc: when,
  stateRevision: 1, dismissedUntilUtc: null, queueEffect, tasteEffect, coverUrl: cover(SEEDS[idx].title),
})

export const feedbackLab: FeedbackLabData = {
  capabilities: { feedback: true, signalOverrides: true, labUi: true, personalAddWeighting: true, animeSignals: true },
  versions: { feedbackRevision: 7, signalRevision: 3 }, rankingMode: 'semantic',
  summary: { visibleShelf: 12, personalAdds: 6, ratedSources: 4, readSources: 10, excluded: 1, hidden: 1, dismissed: 1, exposed: 1, liked: 1, disliked: 1, pushingDown: 2 },
  avoids: [{ label: 'Mecha', kind: 'tag', support: 3, share: 0.2, positiveShare: 0.04, positiveSupport: 1, shelfCount: 12, examples: [{ mangaBakaId: BASE_ID + 7, title: SEEDS[7].title }] }],
  sources: catalogue.slice(0, 8).map((c, i) => ({
    mangaBakaId: c.mangaBakaId, title: c.title, addedAtUtc: i % 2 === 0 ? daysAgo(30 + i * 9) : null,
    rating: i < 4 ? c.rating : null, coverUrl: cover(c.id), genres: c.genres, isRead: c.read > 0, excluded: c.id === 3,
  })),
  activity: {
    items: [
      activity(41, 1, 'like', hoursAgo(2), 'none', 'positive-title'),
      activity(40, 7, 'dislike', hoursAgo(20), 'suppressed', 'negative-taste'),
      activity(38, 17, 'dismiss', daysAgo(6), 'suppressed', 'temporary'),
    ],
    nextCursor: null, feedbackRevision: 7, signalRevision: 3,
  },
  steering: [
    { mangaBakaId: catalogue[0].mangaBakaId, title: catalogue[0].title, coverUrl: cover(1), weight: 2, source: 'rating', value: 10 },
    { mangaBakaId: catalogue[4].mangaBakaId, title: catalogue[4].title, coverUrl: cover(5), weight: 1.6, source: 'liked', value: null },
    { mangaBakaId: catalogue[9].mangaBakaId, title: catalogue[9].title, coverUrl: cover(10), weight: 1.4, source: 'read', value: 40 },
    { mangaBakaId: catalogue[6].mangaBakaId, title: catalogue[6].title, coverUrl: cover(7), weight: 0.6, source: 'read', value: 1 },
  ],
  recommendationAdds: { added: 6, started: 4, finished: 2, waiting: [{ seriesId: 12, title: catalogue[11].title, coverUrl: cover(12) }] },
}

export const feedbackLabEmpty: FeedbackLabData = {
  ...feedbackLab,
  summary: { visibleShelf: 0, personalAdds: 0, ratedSources: 0, readSources: 0, excluded: 0, hidden: 0, dismissed: 0, exposed: 0, liked: 0, disliked: 0, pushingDown: 0 },
  avoids: [], sources: [], activity: { items: [], nextCursor: null, feedbackRevision: 0, signalRevision: 0 }, steering: [], recommendationAdds: null,
}

export const signalOverrides: SignalOverrideState[] = [{ mangaBakaId: catalogue[2].mangaBakaId, ignoreAsSeed: true, revision: 1 }]

const animeEntry = (
  key: string, title: string, services: string[], score: number | null,
  status: AnimeSignalEntry['status'], role: AnimeSignalEntry['role'], manga: number | null, extra: Partial<AnimeSignalEntry> = {},
): AnimeSignalEntry => ({
  key, services, animeCount: 1, title, score, status,
  mangaBakaId: manga ? catalogue[manga - 1].mangaBakaId : null,
  mangaTitle: manga ? catalogue[manga - 1].title : null,
  mangaCoverUrl: manga ? cover(manga) : null, role, supersededBy: null, ...extra,
})

export const animeSignals: AnimeSignalsData = {
  enabled: true, instanceEnabled: true, lastSyncAtUtc: hoursAgo(9), syncing: false, progress: null,
  services: ['AniList', 'MyAnimeList'], strength: 'balanced',
  strengths: [{ value: 'subtle', ratingShare: 0.25, topSeedWeight: 0.6 }, { value: 'balanced', ratingShare: 0.5, topSeedWeight: 0.8 }, { value: 'full', ratingShare: 1, topSeedWeight: 1 }],
  counts: { total: 7, matched: 5, positive: 2, avoided: 1, neutral: 1, superseded: 1, unmatched: 2 },
  pull: [{ genre: 'Mystery', anime: 0.5, read: 0.2, animeCount: 12 }, { genre: 'Sports', anime: 0.33, read: 0.1, animeCount: 12 }],
  entries: [
    animeEntry('a1', 'Clockwork Tea House: The Animation', ['AniList', 'MyAnimeList'], 8.6, 'Completed', 'positive', 7, { animeCount: 2 }),
    animeEntry('a2', 'Lanterns Over Kasumi', ['AniList'], 9.1, 'Completed', 'positive', 1),
    animeEntry('a3', 'Iron Petal Academy', ['MyAnimeList'], 4.2, 'Dropped', 'avoided', 3),
    animeEntry('a4', 'Paper Moon Detective', ['AniList'], null, 'Watching', 'neutral', 4),
    animeEntry('a5', 'The Ninth Kitchen', ['AniList'], 7.8, 'Completed', 'superseded', 2, { supersededBy: 'library' }),
    animeEntry('a6', 'Sandcastle Dispatch', ['MyAnimeList'], 6.5, 'OnHold', 'unmatched', null),
    animeEntry('a7', 'Moonrise Courier Service', ['AniList'], 8.0, 'Planning', 'unmatched', null),
  ],
}

export const animeSignalsOff: AnimeSignalsData = {
  ...animeSignals, enabled: false,
  entries: animeSignals.entries.map((e) => ({ ...e, role: e.mangaBakaId ? 'neutral' : 'unmatched' })),
  counts: { total: 7, matched: 5, positive: 0, avoided: 0, neutral: 5, superseded: 0, unmatched: 2 },
}

export const animeSignalsSyncing: AnimeSignalsData = { ...animeSignals, syncing: true, progress: { looked: 18, total: 42 } }

export const indexStatusReady: RecommendationIndexStatus = {
  modelPresent: true, dumpPresent: true, vectorCount: 148_220, recommendableTotal: 148_220, running: false, phase: 'idle',
  embedded: 0, scanned: 148_220, startedAt: daysAgo(7), finishedAt: daysAgo(7), lastEmbedded: 0, lastError: null,
  estimatedSecondsRemaining: null, prebuiltEnabled: true, prebuiltInstalledAt: daysAgo(7), embeddingModel: 'base',
  useFullDump: false, modelSwitching: false, modelSwitchError: null,
}

export const indexStatusBuilding: RecommendationIndexStatus = {
  ...indexStatusReady, vectorCount: 52_000, running: true, phase: 'embedding', embedded: 12_400,
  scanned: 64_400, estimatedSecondsRemaining: 2_700, prebuiltInstalledAt: null, finishedAt: null,
}
export const indexStatusOff: RecommendationIndexStatus = { ...indexStatusReady, vectorCount: 0, embeddingModel: 'off', prebuiltInstalledAt: null }
export const indexStatusMissing: RecommendationIndexStatus = {
  ...indexStatusReady, vectorCount: 0, prebuiltInstalledAt: null, startedAt: null, finishedAt: null,
  lastError: 'The prebuilt index was built for a different model version.',
}

const makePreview = (providerId: string, status: SeriesPreview['status'], extra: Partial<SeriesPreview> = {}): SeriesPreview => ({
  providerId: Number(providerId), status, error: null, sourceName: 'MangaDex', sourceDisplayName: 'MangaDex',
  chapterLabel: '1', pageCount: 6, version: 'v1', ready: Array(6).fill(true), ...extra,
})
export const previewReady = (providerId: string) => makePreview(providerId, 'ready')
export const previewFetching = (providerId: string) => makePreview(providerId, 'fetching', { pageCount: 8, ready: [true, true, true, false, false, false, false, false] })
export const previewFailed = (providerId: string) => makePreview(providerId, 'failed', {
  error: 'No source could serve the first chapter.', sourceName: null, sourceDisplayName: null, chapterLabel: null, pageCount: null, version: null, ready: [],
})

export const creatorWorks = (): RecommendationItem[] => [
  ownedItem(1, { authorMatch: true }), ownedItem(10, { authorMatch: true }),
  ...items(0, 10).map((i) => ({ ...i, authorMatch: true })),
]

export { SEEDS as seedTitles }

export function rabbitHoleFor(id: string, visited: readonly string[] = []): RabbitHole {
  const skip = new Set([id, ...visited])
  const pool = Array.from({ length: 24 }, (_, n) => catalogueItem(n)).filter(
    (item, i, all) => !skip.has(item.providerId) && all.findIndex((o) => o.providerId === item.providerId) === i,
  )
  const lanes: HopLens[] = ['feel', 'votes', 'finished', 'deeper', 'author']
  const laneItems = lanes.map((lens, l) => ({
    lens,
    items: pool.filter((_, i) => (i + l) % 2 === 0).slice(0, 6).map((item) => ({ ...item, matchedGenres: [], matchedTags: item.matchedTags.slice(0, 1) })),
  }))
  const used = new Set<string>()
  const mixed = (['votes', 'feel', 'finished', 'feel', 'deeper', 'votes', 'author'] as HopLens[]).flatMap((lens) => {
    const item = laneItems.find((l) => l.lens === lens)?.items.find((i) => !used.has(i.providerId))
    if (!item) return []
    used.add(item.providerId)
    return [{ lens, item }]
  })
  return { lanes: laneItems.filter((l) => l.items.length > 0), mixed, author: 'Mio Tachibana' }
}
