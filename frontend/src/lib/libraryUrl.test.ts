import { describe, expect, it } from 'vitest'
import type { LibraryFilterSpec } from '../api/types'
import { paramsToSpec, specForVisit, specToParams } from './libraryUrl'

// Only what these addresses touch: a field without a default counts as unset.
const defaults = { query: '', sort: 'added', sortDir: '', status: 'all', monitored: 'all', completeness: 'all' } as unknown as LibraryFilterSpec
const sorts = ['added', 'title', 'incomplete']
const addressOf = (spec: Partial<LibraryFilterSpec>) => specToParams({ ...defaults, ...spec }, defaults).toString()

function visit(address: string, { shown = {}, left }: { shown?: Partial<LibraryFilterSpec>; left?: Partial<LibraryFilterSpec> } = {}) {
  return specForVisit({
    address: new URLSearchParams(address),
    left: left && addressOf(left),
    shown: addressOf(shown),
    sorts,
    defaults,
  })
}

describe('the status in an address', () => {
  const read = (address: string) => paramsToSpec(new URLSearchParams(address), sorts)

  it('repeats for several, in the order they were picked and ahead of the other filters', () => {
    expect(addressOf({ statuses: ['Ongoing', 'Hiatus'], types: ['manhwa'] })).toBe('status=Ongoing&status=Hiatus&types=manhwa')
    expect(read('status=Ongoing&status=Hiatus&status=Ongoing')).toEqual({ statuses: ['Ongoing', 'Hiatus'] })
  })

  it('stays as it was for one, also from a filter saved with one', () => {
    expect(addressOf({ statuses: ['Hiatus'] })).toBe('status=Hiatus')
    expect(addressOf({ status: 'Hiatus' })).toBe('status=Hiatus')
    expect(read('status=Hiatus')).toEqual({ statuses: ['Hiatus'] })
  })

  it('is left out for none, and "all" asks for any status', () => {
    expect(addressOf({ statuses: [] })).toBe('')
    expect(read('status=')).toBeNull()
    expect(read('status=all')).toEqual({ statuses: [] })
  })
})

describe('specForVisit', () => {
  it('lets an address with filters win over what the page had', () => {
    expect(visit('completeness=behind&sort=incomplete', { shown: { status: 'Hiatus', sort: 'title' } })).toEqual({
      ...defaults,
      completeness: 'behind',
      sort: 'incomplete',
    })
  })

  it('leaves the page as it was for an address without any', () => {
    expect(visit('', { shown: { status: 'Hiatus' } })).toBeNull()
  })

  it('takes an address with nothing usable, or only a view, for one without filters', () => {
    expect(visit('bogus=1&sort=nope', { shown: { status: 'Hiatus' } })).toBeNull()
    expect(visit('view=table', { shown: { status: 'Hiatus' } })).toBeNull()
  })

  it('changes nothing when the page already shows what is asked, so a saved filter stays on', () => {
    expect(visit('status=Completed', { shown: { status: 'Completed' } })).toBeNull()
    expect(visit('sort=added&status=Completed', { shown: { status: 'Completed' } })).toBeNull()
    expect(visit('status=Ongoing&status=Hiatus', { shown: { statuses: ['Ongoing', 'Hiatus'] } })).toBeNull()
  })

  it('shows on Back what the entry held, filters or not', () => {
    expect(visit('', { shown: { status: 'Completed' }, left: {} })).toEqual(defaults)
    expect(visit('status=Hiatus', { shown: { status: 'Completed' }, left: { status: 'Hiatus' } })).toEqual({
      ...defaults,
      statuses: ['Hiatus'],
    })
  })

  it('goes by what was typed rather than an address that had not caught up', () => {
    expect(visit('', { shown: { query: 'lantern' }, left: { query: 'lantern' } })).toBeNull()
  })
})
