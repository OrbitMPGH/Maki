import { describe, expect, it } from 'vitest'
import type { HealthCheck } from '../api/health'
import type { NeedsYouEntry } from '../api/needsYou'
import { checkIdsOf, hideStateOf, isOpenIssue, splitChecks } from './healthHide'

const check = (id: string, status = 'warning', patch: Partial<HealthCheck> = {}): HealthCheck => ({
  id,
  category: 'storage',
  status,
  message: id,
  checkedAt: '2026-12-26T09:00:00Z',
  acknowledged: false,
  ...patch,
})

const entry = (facts: Record<string, unknown>) => ({ id: 'x', facts }) as NeedsYouEntry

it('reads the checks behind an entry, and none where there are none', () => {
  expect(checkIdsOf(entry({ checkIds: ['root:1', 'legacy:root:1'] }))).toEqual(['root:1', 'legacy:root:1'])
  expect(checkIdsOf(entry({ problem: 'missing' }))).toEqual([])
  expect(checkIdsOf(entry({ checkIds: 'root:1' }))).toEqual([])
})

it('counts a problem nobody hid', () => {
  expect(isOpenIssue(check('a'))).toBe(true)
  expect(isOpenIssue(check('a', 'unavailable'))).toBe(true)
  expect(isOpenIssue(check('a', 'error', { acknowledged: true }))).toBe(false)
  expect(isOpenIssue(check('a', 'pending'))).toBe(false)
})

describe('splitChecks', () => {
  it('leaves out what the group shows', () => {
    const checks = [check('root:1', 'error'), check('job'), check('ok', 'healthy')]
    const split = splitChecks(checks, [entry({ checkIds: ['root:1'] })])
    expect(split.open.map((c) => c.id)).toEqual(['job'])
    expect(split.hidden).toEqual([])
    expect(split.passing.map((c) => c.id)).toEqual(['ok'])
  })

  it('shows a check as hidden while the group still names it', () => {
    const split = splitChecks([check('root:1', 'error', { acknowledged: true })], [entry({ checkIds: ['root:1'] })])
    expect(split.open).toEqual([])
    expect(split.hidden.map((c) => c.id)).toEqual(['root:1'])
  })

  it('keeps a passing check that is hidden for good with the passing ones', () => {
    const split = splitChecks([check('a', 'healthy', { acknowledged: true, hiddenFor: 'good' })], [])
    expect(split.hidden).toEqual([])
    expect(split.passing).toHaveLength(1)
  })
})

describe('hideStateOf', () => {
  it('sends each check back to its own state', () => {
    const until = '2027-01-02T09:00:00Z'
    const checks = [
      check('a'),
      check('b', 'error', { acknowledged: true, hiddenFor: 'week', hiddenUntil: until }),
      check('c', 'error', { acknowledged: true, hiddenFor: 'good' }),
      check('d'),
    ]
    expect(hideStateOf(['a', 'b', 'c', 'd'], checks)).toEqual([
      { ids: ['a', 'd'], for: null, until: undefined },
      { ids: ['b'], for: 'week', until },
      { ids: ['c'], for: 'good', until: undefined },
    ])
  })

  it('takes a check hidden before there was a choice as until it gets worse', () => {
    expect(hideStateOf(['a'], [check('a', 'warning', { acknowledged: true })])).toEqual([{ ids: ['a'], for: 'worse', until: undefined }])
  })

  it('shows again what the page does not know', () => {
    expect(hideStateOf(['gone'], [])).toEqual([{ ids: ['gone'], for: null, until: undefined }])
  })
})
