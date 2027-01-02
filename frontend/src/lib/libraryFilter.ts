import type { LibraryFilterSpec, SeriesDto } from '../api/types'
import { missingCount } from '../api/hooks'
import { seriesProgressVisual } from '../components/ui/status'
import { shownRating } from './rating'
import { statusesOf } from './statusFilter'

export const DEFAULT_SPEC: LibraryFilterSpec = {
  query: '',
  status: 'all',
  statuses: [],
  types: [],
  tagIds: [],
  tagMatch: 'any',
  monitored: 'all',
  completeness: 'all',
  sort: 'added',
  sortDir: '',
  excludeTagIds: [],
  excludeGenres: [],
  untaggedOnly: false,
  genres: [],
  genreMatch: 'any',
  metadataTags: [],
  metadataTagMatch: 'any',
  readMin: 0,
  readMax: 100,
  chapterMin: null,
  chapterMax: null,
  chapterMode: 'downloaded',
  contentRatings: [],
  sources: [],
  sourceMatch: 'any',
  sourceState: 'all',
  fileSources: [],
  fileSourceMatch: 'any',
  qualityProfile: 'all',
  ratingState: 'all',
  ratingMin: 1,
  ratingMax: 10,
  communityRatingMin: 0,
  communityRatingMax: 10,
  readingStatuses: [],
  yearMin: null,
  yearMax: null,
  credits: [],
  publishers: [],
  rootFolderIds: [],
  incognito: 'all',
  muted: 'all',
  anime: 'all',
  numberingClash: 'all',
  overrides: [],
  addedWithinDays: null,
  groupBy: 'none',
}

/** Quality profile filter value for series with no pin of their own. */
export const DEFAULT_PROFILE_FILTER = 'default'

const DAY_MS = 86_400_000

/** The spec with every field filled in. A filter saved by an older build lacks some, or has them as null. */
export function fullSpec(spec: Partial<LibraryFilterSpec>): LibraryFilterSpec {
  const given = Object.entries(spec).filter(([, value]) => value != null)
  return { ...DEFAULT_SPEC, ...Object.fromEntries(given) }
}

export interface LibraryFilterContext {
  /** Whether anything tracks reading. Without it read progress counts as nothing. */
  readTracking: boolean
  /** The series saved on this device. Null when that list isn't loaded or isn't asked for. */
  onDevice: ReadonlySet<number> | null
}

/** Every name credited for story or art, split the way the series page splits them. */
export function creditsOf(s: SeriesDto): string[] {
  const names = new Set<string>()
  for (const credit of [s.authorStory, s.authorArt]) {
    for (const name of (credit ?? '').split(',')) {
      const trimmed = name.trim()
      if (trimmed !== '') names.add(trimmed)
    }
  }
  return [...names]
}

/**
 * The number the chapter-count filter compares against: what's on disk, or the same total the
 * cards show (wanted chapters, falling back to every known chapter when nothing is wanted).
 */
export function chapterCount(s: SeriesDto, mode: string): number {
  return mode === 'total' ? s.wantedChapterCount || s.knownChapterCount || 0 : s.chapterFileCount
}

/**
 * The percentage the cover's read ring shows, so the filter agrees with it. A series with no read
 * progress counts as 0% rather than being dropped: the whole library would otherwise vanish the
 * moment the slider left 0.
 */
function readPercent(s: SeriesDto, readTracking: boolean): number {
  return Math.round(seriesProgressVisual(s, readTracking).readPct ?? 0)
}

/** `any` = OR (carries at least one), `all` = AND (carries every one). */
function matches<T>(wanted: T[], has: T[] | undefined, mode: string): boolean {
  const owned = has ?? []
  return mode === 'all' ? wanted.every((w) => owned.includes(w)) : wanted.some((w) => owned.includes(w))
}

/** `all` is filtered out before this. */
function matchesSourceState(s: SeriesDto, state: string): boolean {
  const linked = s.sources ?? []
  const enabled = s.enabledSources ?? []
  switch (state) {
    case 'none':
      return linked.length === 0
    case 'hasDisabled':
      return linked.length > enabled.length
    case 'noneEnabled':
      return linked.length > 0 && enabled.length === 0
    case 'hasEnabled':
      return enabled.length > 0
    default:
      return true
  }
}

type Test = (s: SeriesDto) => boolean

/** One test per filter that is set, so a spec that sets two costs two. */
function testsFor(asked: LibraryFilterSpec, ctx: LibraryFilterContext): Test[] {
  const spec = fullSpec(asked)
  const tests: Test[] = []
  const list = <T>(values: T[] | null | undefined, make: (values: T[]) => Test) => {
    if (values && values.length > 0) tests.push(make(values))
  }
  const { onDevice } = ctx

  if (onDevice) tests.push((s) => onDevice.has(s.id))
  list(statusesOf(spec), (v) => (s) => v.includes(s.status))
  list(spec.types, (v) => (s) => s.type != null && v.includes(s.type))
  list(spec.readingStatuses, (v) => (s) => v.includes(s.readingStatus))
  if (spec.untaggedOnly) {
    tests.push((s) => (s.tagIds ?? []).length === 0)
  } else {
    list(spec.tagIds, (v) => (s) => matches(v, s.tagIds, spec.tagMatch))
    list(spec.excludeTagIds, (v) => (s) => !v.some((id) => (s.tagIds ?? []).includes(id)))
  }
  list(spec.genres, (v) => (s) => matches(v, s.genres, spec.genreMatch))
  list(spec.excludeGenres, (v) => (s) => !v.some((g) => (s.genres ?? []).includes(g)))
  list(spec.metadataTags, (v) => (s) => matches(v, s.metadataTags, spec.metadataTagMatch))
  // A series not yet refreshed since the column was added has no rating to check against:
  // excluded rather than assumed safe, since this filter exists to gate content.
  list(spec.contentRatings, (v) => (s) => s.contentRating != null && v.includes(s.contentRating))
  if (spec.ratingState === 'unrated') {
    tests.push((s) => shownRating(s) == null)
  } else if (spec.ratingState === 'rated') {
    const [min, max] = [spec.ratingMin ?? 1, spec.ratingMax ?? 10]
    tests.push((s) => {
      const rating = shownRating(s)
      return rating != null && rating >= min && rating <= max
    })
  }
  const [scoreMin, scoreMax] = [spec.communityRatingMin ?? 0, spec.communityRatingMax ?? 10]
  if (scoreMin > 0 || scoreMax < 10) {
    tests.push((s) => s.communityRating != null && s.communityRating >= scoreMin && s.communityRating <= scoreMax)
  }
  if (spec.monitored !== 'all') tests.push((s) => s.monitored === (spec.monitored === 'monitored'))
  const profile = spec.qualityProfile ?? 'all'
  if (profile !== 'all') {
    tests.push((s) => (profile === DEFAULT_PROFILE_FILTER ? s.upgradeProfileId == null : String(s.upgradeProfileId) === profile))
  }
  if (spec.completeness !== 'all') {
    tests.push((s) => (spec.completeness === 'behind' ? missingCount(s) > 0 : missingCount(s) <= 0))
  }
  const { yearMin, yearMax, chapterMin, chapterMax } = spec
  if (yearMin != null || yearMax != null) {
    tests.push((s) => s.year != null && (yearMin == null || s.year >= yearMin) && (yearMax == null || s.year <= yearMax))
  }
  list(spec.credits, (v) => (s) => creditsOf(s).some((name) => v.includes(name)))
  list(spec.publishers, (v) => (s) => s.publisher != null && v.includes(s.publisher))
  list(spec.rootFolderIds, (v) => (s) => v.includes(s.rootFolderId))
  const { incognito = 'all', muted = 'all', anime = 'all', numberingClash = 'all', addedWithinDays } = spec
  if (incognito !== 'all') tests.push((s) => (s.incognito !== 'Off') === (incognito === 'on'))
  if (muted !== 'all') tests.push((s) => (s.notificationMode === 'Muted') === (muted === 'muted'))
  if (anime !== 'all') tests.push((s) => s.hasAnime === (anime === 'has'))
  if (numberingClash !== 'all') tests.push((s) => (s.numberingClash != null) === (numberingClash === 'clash'))
  list(
    spec.overrides,
    (v) => (s) =>
      (v.includes('readCleanup') && s.readFileCleanup !== 'Default') ||
      (v.includes('pageConversion') && s.pageConversion !== 'Default'),
  )
  if (addedWithinDays != null) {
    const cutoff = Date.now() - addedWithinDays * DAY_MS
    tests.push((s) => (Date.parse(s.added) || 0) >= cutoff)
  }
  if (spec.sourceState !== 'all') tests.push((s) => matchesSourceState(s, spec.sourceState))
  list(spec.sources, (v) => (s) => matches(v, s.sources, spec.sourceMatch))
  list(spec.fileSources, (v) => (s) => matches(v, s.fileSources, spec.fileSourceMatch))
  if (chapterMin != null || chapterMax != null) {
    tests.push((s) => {
      const n = chapterCount(s, spec.chapterMode)
      return (chapterMin == null || n >= chapterMin) && (chapterMax == null || n <= chapterMax)
    })
  }
  if (spec.readMin > 0 || spec.readMax < 100) {
    tests.push((s) => {
      const pct = readPercent(s, ctx.readTracking)
      return pct >= spec.readMin && pct <= spec.readMax
    })
  }
  return tests
}

/**
 * The spec's filters, without search and order. Home rails built from a saved filter run this same chain
 * on the server (src/Maki.Api/Services/LibraryFilterEvaluator.cs). Change one, change the other.
 */
export function filterLibrary(series: SeriesDto[], spec: LibraryFilterSpec, ctx: LibraryFilterContext): SeriesDto[] {
  const tests = testsFor(spec, ctx)
  return tests.length === 0 ? [...series] : series.filter((s) => tests.every((test) => test(s)))
}

export interface SeriesTally {
  total: number
  monitored: number
  downloaded: number
  missing: number
}

/** What the figures above a list of series count. */
export function tallySeries(list: readonly SeriesDto[]): SeriesTally {
  const tally = { total: list.length, monitored: 0, downloaded: 0, missing: 0 }
  for (const s of list) {
    tally.downloaded += s.chapterFileCount
    tally.missing += Math.max(0, missingCount(s))
    if (s.monitored) tally.monitored++
  }
  return tally
}
