import type { LibraryFilterSpec, SavedFilterDto, SeriesDto } from '../api/types'
import { READING_STATUSES, type ReadingStatus } from '../components/ui/status'
import { DEFAULT_SPEC, filterLibrary, fullSpec, type LibraryFilterContext } from './libraryFilter'
import { specToParams } from './libraryUrl'
import type { SortChoice } from './missingFigure'

/**
 * The shelves of the Library. Which one is open is never stored: it follows from the filters, so an
 * address, Back and a kept page all open the right one.
 */
export type Shelf =
  | { kind: 'all' }
  | { kind: 'status'; status: ReadingStatus }
  | { kind: 'saved'; id: number }
  | { kind: 'archived' }

export const ALL: Shelf = { kind: 'all' }

export const shelfKey = (shelf: Shelf): string =>
  shelf.kind === 'status' ? `status:${shelf.status}` : shelf.kind === 'saved' ? `saved:${shelf.id}` : shelf.kind

const isStatus = (value: string): value is ReadingStatus => (READING_STATUSES as readonly string[]).includes(value)

export function openShelf({
  archived,
  savedId,
  saved,
  readingStatuses,
}: {
  archived: boolean
  savedId: number | null
  /** Undefined while the list loads: the shelf is then taken at its word. */
  saved: readonly Pick<SavedFilterDto, 'id'>[] | undefined
  readingStatuses: readonly string[]
}): Shelf {
  if (archived) return { kind: 'archived' }
  if (savedId !== null && (saved === undefined || saved.some((f) => f.id === savedId))) return { kind: 'saved', id: savedId }
  const [status, ...others] = readingStatuses
  return status !== undefined && others.length === 0 && isStatus(status) ? { kind: 'status', status } : ALL
}

/** What the page shows: the filters, the saved filter they came from, and the order Missing took the place of. */
export interface ShelfView {
  spec: LibraryFilterSpec
  savedId: number | null
  before: SortChoice | null
}

/** Missing holds the order: it is not the shelf's own. */
const missingHolds = ({ spec, before }: ShelfView) =>
  spec.completeness === 'behind' && before !== null && spec.sort === 'incomplete' && !spec.sortDir

/** The order that belongs to the shelf, also while Missing has put its own in place. */
export function ownOrder(view: ShelfView): SortChoice {
  if (missingHolds(view) && view.before) return view.before
  const { sort, sortDir } = view.spec
  return { sort, dir: sortDir === 'asc' || sortDir === 'desc' ? sortDir : '' }
}

/**
 * The view after a press on All or a reading status. Only the reading status and the order change; the
 * other filters stay. From a saved filter its rules go first, since on another shelf they would have
 * no name.
 */
export function goToShelf(view: ShelfView, from: Shelf, to: Shelf & { kind: 'all' | 'status' }, order: SortChoice): ShelfView {
  const readingStatuses = to.kind === 'status' ? [to.status] : []
  if (from.kind !== 'saved' && missingHolds(view)) {
    return { spec: { ...view.spec, readingStatuses }, savedId: null, before: order }
  }
  const base = from.kind === 'saved' ? DEFAULT_SPEC : view.spec
  return { spec: { ...base, readingStatuses, sort: order.sort, sortDir: order.dir }, savedId: null, before: null }
}

export const openSavedFilter = (filter: Pick<SavedFilterDto, 'id' | 'spec'>): ShelfView => ({
  spec: fullSpec(filter.spec),
  savedId: filter.id,
  before: null,
})

/** The order chosen on a reading status, else reading by last read and the others as All. */
export function orderOf(
  shelf: Shelf & { kind: 'all' | 'status' },
  chosen: Partial<Record<ReadingStatus, SortChoice>>,
  all: SortChoice,
): SortChoice {
  if (shelf.kind === 'all') return all
  return chosen[shelf.status] ?? (shelf.status === 'Reading' ? { sort: 'read', dir: '' } : all)
}

/**
 * Where a new tab opens the Library: the filters of its address (null, they are already there), the
 * saved filter with the star, the shelf last used on this device, All.
 */
export function firstShelf({
  addressHasFilters,
  saved,
  last,
  present,
}: {
  addressHasFilters: boolean
  saved: readonly Pick<SavedFilterDto, 'id' | 'isDefault'>[]
  last: Shelf | null
  present: ReadonlyMap<string, number>
}): Shelf | null {
  if (addressHasFilters) return null
  const starred = saved.find((f) => f.isDefault)
  if (starred) return { kind: 'saved', id: starred.id }
  return last?.kind === 'status' && present.has(last.status) ? last : ALL
}

/** What a stored filter turns into once this reader's page has applied it. */
export interface ShownSpecOptions {
  allowedRatings: readonly string[]
  /** Undefined while the tags load. */
  tagIds: ReadonlySet<number> | undefined
  sorts: readonly string[]
  defaultDirs: Readonly<Record<string, string>>
  groups: readonly string[]
}

export function shownSpec(asked: LibraryFilterSpec, opts: ShownSpecOptions): LibraryFilterSpec {
  const spec = fullSpec(asked)
  const known = (ids: number[] | null | undefined) =>
    spec.untaggedOnly ? [] : (ids ?? []).filter((id) => opts.tagIds === undefined || opts.tagIds.has(id))
  const sort = opts.sorts.includes(spec.sort) ? spec.sort : opts.sorts[0]
  const rated = spec.ratingState === 'rated'
  return {
    ...spec,
    tagIds: known(spec.tagIds),
    excludeTagIds: known(spec.excludeTagIds),
    contentRatings: (spec.contentRatings ?? []).filter((r) => opts.allowedRatings.includes(r)),
    // The window stays behind when the rating filter goes off, and does nothing then.
    ratingMin: rated ? spec.ratingMin : DEFAULT_SPEC.ratingMin,
    ratingMax: rated ? spec.ratingMax : DEFAULT_SPEC.ratingMax,
    groupBy: opts.groups.includes(spec.groupBy ?? '') ? spec.groupBy : 'none',
    sort,
    sortDir: spec.sortDir === opts.defaultDirs[sort] ? '' : spec.sortDir,
  }
}

/** Whether two filters show the same, whatever order their lists were put together in. */
export function sameSpec(a: LibraryFilterSpec, b: LibraryFilterSpec, opts: ShownSpecOptions): boolean {
  const parts = (spec: LibraryFilterSpec) =>
    [...specToParams(shownSpec(spec, opts), DEFAULT_SPEC)].map(([key, value]) => JSON.stringify([key, value])).sort()
  const [left, right] = [parts(a), parts(b)]
  return left.length === right.length && left.every((part, i) => part === right[i])
}

/** Series per reading status, in one pass. A status without any is absent. */
export function tallyStatuses(series: readonly SeriesDto[]): Map<string, number> {
  const tally = new Map<string, number>()
  for (const s of series) tally.set(s.readingStatus, (tally.get(s.readingStatus) ?? 0) + 1)
  return tally
}

/** Reading comes first here, where people go most. Everywhere else the statuses keep the order of a series' life. */
export const SHELF_STATUSES: readonly ReadingStatus[] = ['Reading', ...READING_STATUSES.filter((status) => status !== 'Reading')]

/** The statuses that get a shelf: those with series, and the open one. */
export const shownStatuses = (tally: ReadonlyMap<string, number>, open: Shelf): ReadingStatus[] =>
  SHELF_STATUSES.filter((status) => tally.has(status) || (open.kind === 'status' && open.status === status))

/**
 * How many series each saved filter holds. One with a search text has no number: it goes by alternative
 * titles, which the page indexes only while someone searches.
 */
export function countSaved(
  series: SeriesDto[],
  saved: readonly SavedFilterDto[],
  opts: ShownSpecOptions,
  ctx: LibraryFilterContext,
): Map<number, number> {
  const counts = new Map<number, number>()
  for (const f of saved) {
    if ((f.spec.query ?? '').trim() !== '') continue
    counts.set(f.id, filterLibrary(series, shownSpec(f.spec, opts), ctx).length)
  }
  return counts
}

const LS_SHELF = 'library-shelf'
const LS_ORDER = 'library-shelf-order'

/** The status shelf or All last pressed on this device. */
export function readLastShelf(): Shelf | null {
  try {
    const value = localStorage.getItem(LS_SHELF)
    if (value === null) return null
    return isStatus(value) ? { kind: 'status', status: value } : ALL
  } catch {
    return null
  }
}

export function writeLastShelf(shelf: Shelf & { kind: 'all' | 'status' }) {
  try {
    localStorage.setItem(LS_SHELF, shelf.kind === 'status' ? shelf.status : 'all')
  } catch {
    /* a lost preference is not an error */
  }
}

/** The order chosen per status shelf on this device. */
export function readShelfOrders(sorts: readonly string[]): Partial<Record<ReadingStatus, SortChoice>> {
  const orders: Partial<Record<ReadingStatus, SortChoice>> = {}
  try {
    const stored: unknown = JSON.parse(localStorage.getItem(LS_ORDER) ?? '{}')
    if (stored === null || typeof stored !== 'object') return orders
    for (const status of READING_STATUSES) {
      const value = (stored as Record<string, unknown>)[status] as Partial<SortChoice> | null | undefined
      if (typeof value?.sort !== 'string' || !sorts.includes(value.sort)) continue
      orders[status] = { sort: value.sort, dir: value.dir === 'asc' || value.dir === 'desc' ? value.dir : '' }
    }
  } catch {
    /* blocked storage or a damaged record: every shelf has its default order */
  }
  return orders
}

export function writeShelfOrder(status: ReadingStatus, order: SortChoice, sorts: readonly string[]) {
  try {
    localStorage.setItem(LS_ORDER, JSON.stringify({ ...readShelfOrders(sorts), [status]: order }))
  } catch {
    /* a lost preference is not an error */
  }
}
