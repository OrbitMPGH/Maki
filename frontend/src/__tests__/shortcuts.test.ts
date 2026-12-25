import { describe, expect, it } from 'vitest'
import { buildKeyMap, resolveBindings } from '../lib/shortcuts'

describe('resolveBindings', () => {
  it('leaves a key the user chose with their action, not with a default added later', () => {
    const bindings = resolveBindings({ 'reader.bookmark': ['s'] })
    expect(bindings['reader.shiftPairs']).toEqual([])
    expect(buildKeyMap(bindings, true).get('s')).toBe('reader.bookmark')
  })

  it('keeps every default when nothing was changed', () => {
    expect(resolveBindings(undefined)['reader.shiftPairs']).toEqual(['s'])
    expect(resolveBindings({ 'reader.crop': ['x'] })['reader.shiftPairs']).toEqual(['s'])
  })
})
