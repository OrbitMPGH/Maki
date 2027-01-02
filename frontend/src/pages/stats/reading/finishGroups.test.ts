import { describe, expect, it } from 'vitest'
import { finishGroup, sittingsLeft } from './finishGroups'

describe('finishGroup', () => {
  it.each([
    [7199, 'under2'],
    [7200, 'under3'],
    [10_799, 'under3'],
    [10_800, 'longer'],
    [null, null],
  ])('puts %s seconds under %s', (etaSeconds, group) => {
    expect(finishGroup({ etaSeconds })).toBe(group)
  })
})

describe('sittingsLeft', () => {
  it('rounds up, and never to none', () => {
    expect(sittingsLeft({ etaSeconds: 3700, left: 12 }, 1800)).toBe(3)
    expect(sittingsLeft({ etaSeconds: 60, left: 1 }, 1800)).toBe(1)
  })
  it('needs a pace and a usual sitting', () => {
    expect(sittingsLeft({ etaSeconds: null, left: 12 }, 1800)).toBeNull()
    expect(sittingsLeft({ etaSeconds: 3700, left: 12 }, null)).toBeNull()
  })
  it('says nothing for sittings shorter than one chapter', () => {
    expect(sittingsLeft({ etaSeconds: 540, left: 2 }, 40)).toBeNull()
  })
})
