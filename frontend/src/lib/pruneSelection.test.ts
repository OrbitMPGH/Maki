import { describe, expect, it } from 'vitest'
import { pruneSelection } from './pruneSelection'

describe('pruneSelection', () => {
  it('drops ids that are no longer shown', () => {
    expect([...pruneSelection(new Set([1, 2, 3]), new Set([2, 3, 4]))]).toEqual([2, 3])
  })

  it('returns the same set when every selected id is still shown', () => {
    const selected = new Set([1, 2])
    expect(pruneSelection(selected, new Set([1, 2, 3]))).toBe(selected)
  })

  it('returns an empty selection unchanged', () => {
    const selected = new Set<number>()
    expect(pruneSelection(selected, new Set())).toBe(selected)
  })
})
