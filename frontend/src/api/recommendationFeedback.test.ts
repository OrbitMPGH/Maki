import { expect, it } from 'vitest'
import { affectedKeys } from './recommendationFeedback'

// A creator page marks what is in the library, so adding or removing a series has to ask for it again.
it('asks for creator pages again when the library or the feedback changes', () => {
  expect(affectedKeys).toContain('creator')
})
