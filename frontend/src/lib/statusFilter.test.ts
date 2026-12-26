import { describe, expect, it } from 'vitest'
import type { LibraryFilterSpec } from '../api/types'
import { specToParams } from './libraryUrl'
import { statusesOf, statusFields } from './statusFilter'

describe('statusesOf', () => {
  it('reads the list, and the single status of an older filter', () => {
    expect(statusesOf({ status: 'all', statuses: ['Ongoing', 'Hiatus'] })).toEqual(['Ongoing', 'Hiatus'])
    expect(statusesOf({ status: 'Hiatus' })).toEqual(['Hiatus'])
    expect(statusesOf({ status: 'Hiatus', statuses: null })).toEqual(['Hiatus'])
    expect(statusesOf({ status: 'Hiatus', statuses: [] })).toEqual(['Hiatus'])
  })

  it('lets the list decide when both are there', () => {
    expect(statusesOf({ status: 'Completed', statuses: ['Ongoing'] })).toEqual(['Ongoing'])
  })

  it('is empty for any status', () => {
    expect(statusesOf({ status: 'all' })).toEqual([])
    expect(statusesOf({ status: 'all', statuses: [] })).toEqual([])
    expect(statusesOf({})).toEqual([])
  })

  it('hands back the same list, so what depends on it does not run again', () => {
    const statuses = ['Ongoing', 'Hiatus']
    expect(statusesOf({ status: 'all', statuses })).toBe(statuses)
  })
})

describe('statusFields', () => {
  it('leaves an older build the one status, or none when there are several', () => {
    expect(statusFields(['Hiatus'])).toEqual({ status: 'Hiatus', statuses: ['Hiatus'] })
    expect(statusFields(['Ongoing', 'Hiatus'])).toEqual({ status: 'all', statuses: ['Ongoing', 'Hiatus'] })
    expect(statusFields([])).toEqual({ status: 'all', statuses: [] })
  })
})

describe('a saved filter compared with what is on', () => {
  const defaults = { query: '', sort: 'added', status: 'all', statuses: [] } as unknown as LibraryFilterSpec
  const shown = (spec: Partial<LibraryFilterSpec>) => specToParams({ ...defaults, ...spec }, defaults).toString()

  it('does not call an older filter with one status changed', () => {
    const saved = { sort: 'title', status: 'Hiatus' }
    const applied = { sort: 'title', ...statusFields(statusesOf(saved)) }
    expect(shown(applied)).toBe(shown(saved))
    expect(shown({ ...applied, ...statusFields(['Hiatus', 'Ongoing']) })).not.toBe(shown(saved))
  })
})
