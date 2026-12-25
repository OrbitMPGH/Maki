import { expect, it } from 'vitest'
import { escapeStep } from './overlayKeys'

it('closes one layer at a time, the strip first and the reader last', () => {
  const open = { strip: true, bars: true, earlyEnd: true }
  expect(escapeStep(open)).toBe('strip')
  expect(escapeStep({ ...open, strip: false })).toBe('bars')
  expect(escapeStep({ ...open, strip: false, bars: false })).toBe('end')
  expect(escapeStep({ strip: false, bars: false, earlyEnd: false })).toBe('reader')
})
