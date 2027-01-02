import { beforeEach, describe, expect, it } from 'vitest'
import type { LibraryFilterSpec, SavedFilterDto, SeriesDto } from '../api/types'
import { DEFAULT_SPEC, filterLibrary } from './libraryFilter'
import {
  ALL,
  countSaved,
  firstShelf,
  goToShelf,
  openSavedFilter,
  openShelf,
  orderOf,
  ownOrder,
  readLastShelf,
  readShelfOrders,
  sameSpec,
  shownSpec,
  shownStatuses,
  tallyStatuses,
  writeLastShelf,
  writeShelfOrder,
  type Shelf,
  type ShelfView,
  type ShownSpecOptions,
} from './libraryShelves'
import { paramsToSpec, specToParams } from './libraryUrl'
import { pressMissing } from './missingFigure'

type StatusShelf = Shelf & { kind: 'status' }
const COMPLETED: StatusShelf = { kind: 'status', status: 'Completed' }
const READING: StatusShelf = { kind: 'status', status: 'Reading' }
const ADDED = { sort: 'added', dir: '' } as const
const SORTS = ['added', 'title', 'incomplete', 'read']

const spec = (over: Partial<LibraryFilterSpec> = {}): LibraryFilterSpec => ({ ...DEFAULT_SPEC, ...over })
const view = (over: Partial<LibraryFilterSpec> = {}): ShelfView => ({ spec: spec(over), savedId: null, before: null })
const saved = (id: number, over: Partial<LibraryFilterSpec> = {}, isDefault = false): SavedFilterDto => ({
  id,
  name: `Filter ${id}`,
  spec: spec(over),
  sortOrder: id,
  isDefault,
})
const opts: ShownSpecOptions = {
  allowedRatings: ['safe', 'suggestive'],
  tagIds: new Set([1, 2]),
  sorts: SORTS,
  defaultDirs: { added: 'desc', title: 'asc' },
  groups: ['none', 'status'],
}

/** The shelf that is open for a view, with these saved filters. */
const shelfOf = (v: ShelfView, filters: SavedFilterDto[] | undefined = [], archived = false) =>
  openShelf({ archived, savedId: v.savedId, saved: filters, readingStatuses: v.spec.readingStatuses })

beforeEach(() => localStorage.clear())

describe('the open shelf', () => {
  it('is Archived under its own address, whatever is filtered', () => {
    expect(shelfOf(view({ readingStatuses: ['Reading'] }), [], true)).toEqual({ kind: 'archived' })
  })

  it('is the saved filter that was opened', () => {
    expect(shelfOf(openSavedFilter(saved(3)), [saved(3)])).toEqual({ kind: 'saved', id: 3 })
  })

  it('is the one reading status that is chosen', () => {
    expect(shelfOf(view({ readingStatuses: ['Completed'] }))).toEqual(COMPLETED)
  })

  it('is All with no status chosen', () => {
    expect(shelfOf(view())).toEqual(ALL)
    expect(shelfOf(view({ tagIds: [1], statuses: ['Completed'] }))).toEqual(ALL)
  })

  it('is All with two or more, and with a status it does not know', () => {
    expect(shelfOf(view({ readingStatuses: ['Reading', 'Completed'] }))).toEqual(ALL)
    expect(shelfOf(view({ readingStatuses: ['Paused'] }))).toEqual(ALL)
  })

  it('is the tab of a saved filter whose spec has exactly one status, not the status tab', () => {
    const one = saved(4, { readingStatuses: ['Completed'] })
    expect(shelfOf(openSavedFilter(one), [one])).toEqual({ kind: 'saved', id: 4 })
  })

  it('stays the saved filter while its filters are changed, and while the list loads', () => {
    const v = { ...openSavedFilter(saved(3)), spec: spec({ readingStatuses: ['Dropped'], tagIds: [2] }) }
    expect(shelfOf(v, [saved(3)])).toEqual({ kind: 'saved', id: 3 })
    expect(openShelf({ archived: false, savedId: 3, saved: undefined, readingStatuses: [] })).toEqual({ kind: 'saved', id: 3 })
  })

  it('is All once the open saved filter is deleted, with the rows it showed until something is pressed', () => {
    const v = openSavedFilter(saved(3, { tagIds: [1] }))
    expect(shelfOf(v, [saved(5)])).toEqual(ALL)
    expect(v.spec.tagIds).toEqual([1])
  })

  it('follows from an address', () => {
    const at = (search: string) => shelfOf(view(paramsToSpec(new URLSearchParams(search), SORTS) ?? {}))
    expect(at('readingStatuses=Reading')).toEqual(READING)
    // The publication status is a filter, not a shelf.
    expect(at('status=Completed')).toEqual(ALL)
    expect(at('monitored=monitored')).toEqual(ALL)
  })
})

describe('changing shelves', () => {
  it('from status to status keeps a tag filter, the search and the grouping', () => {
    const from = view({ readingStatuses: ['Reading'], tagIds: [1], query: 'one', groupBy: 'status' })
    expect(goToShelf(from, READING, COMPLETED, ADDED)).toEqual({
      spec: spec({ readingStatuses: ['Completed'], tagIds: [1], query: 'one', groupBy: 'status' }),
      savedId: null,
      before: null,
    })
  })

  it('from a status to All takes only the status off', () => {
    const from = view({ readingStatuses: ['Reading'], monitored: 'monitored', sort: 'read' })
    expect(goToShelf(from, READING, ALL as Shelf & { kind: 'all' }, ADDED).spec).toEqual(spec({ monitored: 'monitored' }))
  })

  it('from a saved filter to Completed leaves none of its rules', () => {
    const filter = saved(3, { tagIds: [1], genres: ['Action'], query: 'x', completeness: 'behind', groupBy: 'status', sort: 'title' })
    const next = goToShelf(openSavedFilter(filter), { kind: 'saved', id: 3 }, COMPLETED, ADDED)
    expect(next).toEqual({ spec: spec({ readingStatuses: ['Completed'] }), savedId: null, before: null })
  })

  it('drops the unsaved changes of a saved filter and leaves what is stored alone', () => {
    const filter = saved(3, { tagIds: [1] })
    const before = JSON.stringify(filter)
    const changed = { ...openSavedFilter(filter), spec: spec({ tagIds: [1], genres: ['Action'] }) }
    goToShelf(changed, { kind: 'saved', id: 3 }, COMPLETED, ADDED)
    expect(JSON.stringify(filter)).toBe(before)
    expect(openSavedFilter(filter).spec).toEqual(spec({ tagIds: [1] }))
  })

  it('brings the unsaved changes back from what the address held', () => {
    const changed = spec({ tagIds: [1], genres: ['Action'], sort: 'title', sortDir: 'desc' })
    const address = specToParams(changed, DEFAULT_SPEC).toString()
    expect({ ...DEFAULT_SPEC, ...paramsToSpec(new URLSearchParams(address), SORTS) }).toEqual(changed)
  })

  it('opens a saved filter with all its rules, order and grouping', () => {
    const filter = saved(3, { readingStatuses: ['Reading'], sort: 'title', sortDir: 'desc', groupBy: 'status' })
    expect(openSavedFilter(filter)).toEqual({ spec: filter.spec, savedId: 3, before: null })
    // Saved by a build that didn't know the later fields.
    const old = { query: '', status: 'Completed', sort: 'title' } as LibraryFilterSpec
    expect(openSavedFilter({ id: 9, spec: old }).spec).toEqual(spec({ status: 'Completed', sort: 'title' }))
  })

  it('keeps Missing on, and keeps the new shelf order for when it goes off', () => {
    const on = pressMissing({ completeness: 'all', sort: 'title', dir: '', before: null })
    const from: ShelfView = { spec: spec({ completeness: 'behind', sort: on.sort, sortDir: on.dir }), savedId: null, before: on.before }
    const next = goToShelf(from, ALL, READING, { sort: 'read', dir: '' })
    expect(next.spec).toMatchObject({ completeness: 'behind', sort: 'incomplete', readingStatuses: ['Reading'] })
    const off = pressMissing({ completeness: next.spec.completeness, sort: next.spec.sort, dir: '', before: next.before })
    expect(off).toMatchObject({ completeness: 'all', sort: 'read' })
  })
})

describe('the order of a shelf', () => {
  it('is last read on Reading and as All on the others, until one is chosen', () => {
    const all = { sort: 'title', dir: 'desc' } as const
    expect(orderOf(READING, {}, all)).toEqual({ sort: 'read', dir: '' })
    expect(orderOf(COMPLETED, {}, all)).toEqual(all)
    expect(orderOf(READING, { Reading: ADDED }, all)).toEqual(ADDED)
    expect(orderOf({ kind: 'all' }, { Reading: ADDED }, all)).toEqual(all)
  })

  it('is not the one Missing put in place', () => {
    const before = { sort: 'title', dir: 'desc' } as const
    const missing = { spec: spec({ completeness: 'behind', sort: 'incomplete' }), savedId: null, before }
    expect(ownOrder(missing)).toEqual(before)
    // Chosen while Missing is on: that is the reader's.
    expect(ownOrder({ ...missing, spec: spec({ completeness: 'behind', sort: 'added' }) })).toEqual(ADDED)
  })

  it('is kept on this device per status', () => {
    writeShelfOrder('Completed', { sort: 'title', dir: 'desc' }, SORTS)
    writeShelfOrder('Reading', ADDED, SORTS)
    expect(readShelfOrders(SORTS)).toEqual({ Completed: { sort: 'title', dir: 'desc' }, Reading: ADDED })
  })

  it('ignores a damaged record and an order that is gone', () => {
    localStorage.setItem('library-shelf-order', '{"Reading":{"sort":"gone"},"Completed":{"sort":"title","dir":"up"},"Dropped":4}')
    expect(readShelfOrders(SORTS)).toEqual({ Completed: { sort: 'title', dir: '' } })
    localStorage.setItem('library-shelf-order', 'no')
    expect(readShelfOrders(SORTS)).toEqual({})
  })
})

describe('where the Library opens', () => {
  const present = new Map([['Reading', 3]])
  const first = (over: Partial<Parameters<typeof firstShelf>[0]> = {}) =>
    firstShelf({ addressHasFilters: false, saved: [saved(1)], last: null, present, ...over })

  it('on All on a new device, and never on a saved filter without the star', () => {
    expect(first()).toEqual(ALL)
  })

  it('on the last shelf of this device', () => {
    expect(readLastShelf()).toBeNull()
    writeLastShelf(READING)
    expect(first({ last: readLastShelf() })).toEqual(READING)
    writeLastShelf({ kind: 'all' })
    expect(first({ last: readLastShelf() })).toEqual(ALL)
  })

  it('on the starred filter rather than the last shelf, and on what the address asks before both', () => {
    const starred = [saved(1), saved(2, {}, true)]
    expect(first({ saved: starred, last: READING })).toEqual({ kind: 'saved', id: 2 })
    expect(first({ saved: starred, last: READING, addressHasFilters: true })).toBeNull()
  })

  it('on All when the last shelf was a status without series now', () => {
    expect(first({ last: COMPLETED })).toEqual(ALL)
  })
})

describe('changes to a saved filter', () => {
  it('are none right after opening it, however old it is', () => {
    const old = { status: 'Completed', tagIds: [2, 1, 99], contentRatings: ['safe', 'erotica'], sort: 'title', sortDir: 'asc' }
    const stored = old as unknown as LibraryFilterSpec
    // The page drops a deleted tag and a rating above the ceiling.
    const shown = spec({ statuses: ['Completed'], tagIds: [1, 2], contentRatings: ['safe'], sort: 'title' })
    expect(sameSpec(shown, stored, opts)).toBe(true)
  })

  it('are a filter, an order or a grouping that differs', () => {
    const stored = spec({ tagIds: [1] })
    expect(sameSpec(spec({ tagIds: [1], genres: ['Action'] }), stored, opts)).toBe(false)
    expect(sameSpec(spec({ tagIds: [1], sort: 'title' }), stored, opts)).toBe(false)
    expect(sameSpec(spec({ tagIds: [1], groupBy: 'status' }), stored, opts)).toBe(false)
    expect(sameSpec(spec(), stored, opts)).toBe(false)
  })

  it('are not made by an order or a rating window that does nothing', () => {
    expect(sameSpec(spec({ sortDir: 'desc' }), spec(), opts)).toBe(true)
    expect(sameSpec(spec({ ratingMin: 7 }), spec(), opts)).toBe(true)
    expect(sameSpec(spec({ ratingMin: 7, ratingState: 'rated' }), spec({ ratingState: 'rated' }), opts)).toBe(false)
  })

  it('leave tags alone until the tags are there', () => {
    expect(shownSpec(spec({ tagIds: [99] }), { ...opts, tagIds: undefined }).tagIds).toEqual([99])
  })
})

describe('counts', () => {
  const rows = [
    { id: 1, readingStatus: 'Reading', tagIds: [1], contentRating: 'safe' },
    { id: 2, readingStatus: 'Reading', tagIds: [], contentRating: 'erotica' },
    { id: 3, readingStatus: 'Dropped', tagIds: [1], contentRating: 'safe' },
  ] as unknown as SeriesDto[]

  it('leave a status without series out, except the open one', () => {
    const tally = tallyStatuses(rows)
    expect(Object.fromEntries(tally)).toEqual({ Reading: 2, Dropped: 1 })
    expect(shownStatuses(tally, ALL)).toEqual(['Reading', 'Dropped'])
    expect(shownStatuses(tally, COMPLETED)).toEqual(['Reading', 'Completed', 'Dropped'])
  })

  it('are what opening the saved filter shows, and none with a search text', () => {
    const filters = [saved(1, { tagIds: [1] }), saved(2, { query: 'one' }), saved(3, { contentRatings: ['erotica'] })]
    const ctx = { readTracking: true, onDevice: null }
    const counts = countSaved(rows, filters, opts, ctx)
    expect(counts.get(1)).toBe(filterLibrary(rows, filters[0].spec, ctx).length)
    expect(counts.has(2)).toBe(false)
    // Above the ceiling nothing is left of this filter, and the page shows everything then.
    expect(counts.get(3)).toBe(3)
  })
})
