import { describe, expect, it } from 'vitest'
import type { HealthArea, HealthAreas, HealthCheck } from '../api/health'
import type { NeedsYouEntry } from '../api/needsYou'
import { areaOf, areasKey, pageKey, placeOf, splitAreas, verdictOf, worstState } from './healthAreas'

const check = (id: string, patch: Partial<HealthCheck> = {}): HealthCheck => ({
  id,
  category: 'storage',
  status: 'warning',
  message: id,
  checkedAt: '2026-12-26T09:00:00Z',
  acknowledged: false,
  ...patch,
})

const area = (patch: Partial<HealthArea> = {}): HealthArea => ({ id: 'library', state: 'fine', figure: 'series', ...patch })

const areas = (patch: Partial<HealthAreas> = {}): HealthAreas => ({
  checkedAt: '2026-12-26T09:00:00Z',
  nextCheckAt: null,
  checking: false,
  areas: [area()],
  needs: [],
  openChecks: [],
  ...patch,
})

it('sorts a check into the area the server counts it in', () => {
  expect(areaOf({ id: 'legacy:root:4', category: 'library' })).toBe('storage')
  expect(areaOf({ id: 'legacy:series:4', category: 'library' })).toBe('library')
  expect(areaOf({ id: 'browser', category: 'system' })).toBe('downloads')
  expect(areaOf({ id: 'upscaler', category: 'system' })).toBe('jobs')
  expect(areaOf({ id: 'job:DEFAULT.x', category: 'job' })).toBe('jobs')
  expect(areaOf({ id: 'backup', category: 'system' })).toBe('storage')
})

it('keeps the areas with trouble apart, the worst first, and the others in their order', () => {
  const { trouble, rest } = splitAreas([
    area({ id: 'library', state: 'look' }),
    area({ id: 'files', state: 'hold' }),
    area({ id: 'storage', state: 'broken' }),
    area({ id: 'connections', state: 'fine' }),
    area({ id: 'downloads', state: 'look' }),
    area({ id: 'jobs', state: 'unchecked' }),
  ])
  expect(trouble.map(({ id }) => id)).toEqual(['storage', 'library', 'downloads', 'files'])
  expect(rest.map(({ id }) => id)).toEqual(['connections', 'jobs'])
  expect(splitAreas([area()]).trouble).toEqual([])
})

it('agrees with the page on the same problems in any order, and not on hidden ones', () => {
  const needs = [{ id: 'b' }, { id: 'a' }] as NeedsYouEntry[]
  const checks = [check('two'), check('one'), check('quiet', { acknowledged: true }), check('ok', { status: 'healthy' })]
  expect(areasKey(areas({ needs: ['a', 'b'], openChecks: ['one', 'two'] }))).toBe(pageKey(needs, checks))
  expect(areasKey(areas({ needs: ['a'], openChecks: ['one', 'two'] }))).not.toBe(pageKey(needs, checks))
})

describe('verdictOf', () => {
  it('counts what needs someone before anything else', () => {
    expect(verdictOf(areas({ checkedAt: null }), 2, true)).toBe('needs')
  })
  it('never calls an install that has not checked fine', () => {
    expect(verdictOf(areas({ checkedAt: null }), 0, false)).toBe('unchecked')
    expect(verdictOf(areas({ checkedAt: null }), 0, true)).toBe('checking')
  })
  it('keeps the last result while it checks again', () => {
    expect(verdictOf(areas(), 0, true)).toBe('fine')
  })
  it('says everything works only when no area has anything', () => {
    expect(verdictOf(areas({ areas: [area(), area({ id: 'files', state: 'unchecked' })] }), 0, false)).toBe('fine')
    expect(verdictOf(areas({ areas: [area({ state: 'look' })] }), 0, false)).toBe('open')
    expect(verdictOf(areas({ areas: [area({ id: 'files', state: 'hold' })] }), 0, false)).toBe('open')
  })
})

it('takes the worst state of all', () => {
  expect(worstState([area(), area({ state: 'hold' }), area({ state: 'look' })])).toBe('look')
  expect(worstState([area({ state: 'look' }), area({ state: 'broken' })])).toBe('broken')
  expect(worstState([area(), area({ state: 'unchecked' })])).toBe('unchecked')
})

describe('placeOf', () => {
  it('leads to what the figure counts', () => {
    expect(placeOf(area({ state: 'look', figure: 'noSource' }))).toBe('group')
    expect(placeOf(area())).toBe('library')
    expect(placeOf(area({ id: 'files', state: 'look', figure: 'openFiles' }))).toBe('files')
    expect(placeOf(area({ id: 'files', figure: 'files' }))).toBe('files')
    expect(placeOf(area({ id: 'storage', figure: 'free' }))).toBe('checks')
    expect(placeOf(area({ id: 'downloads', state: 'look', figure: 'failed' }))).toBe('queue')
    expect(placeOf(area({ id: 'downloads', figure: 'finished' }))).toBe('activity')
    expect(placeOf(area({ id: 'jobs', state: 'broken', figure: 'failedJobs' }))).toBe('jobs')
  })
  it('leads to what is wrong when the figure counts something else', () => {
    expect(placeOf(area({ id: 'files', state: 'look', figure: 'files' }))).toBe('repairs')
    expect(placeOf(area({ id: 'downloads', state: 'broken', figure: 'finished' }))).toBe('checks')
    expect(placeOf(area({ id: 'jobs', state: 'look', figure: 'ranJobs' }))).toBe('checks')
  })
})
