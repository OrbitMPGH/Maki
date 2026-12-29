import { expect, it } from 'vitest'
import { coverSrcSet, smallCoverUrl } from './coverSrcSet'
import { coverBlur, coverWaitStyle, thumbHashStyle } from './thumbhash'

// Blue over yellow, from the original encoder. `src/Maki.Core/Images/ThumbHash.cs` is held to the same string.
const HASH = 'n/gJ3Qx4eHCIiIioiIhoeIhwhwiH'
const COVER = '/api/v1/mediacover/7/cover.jpg?v=42'
const WITH_BLUR = `${COVER}#n_gJ3Qx4eHCIiIioiIhoeIhwhwiH`

it('reads the blur off the address of an own cover', () => {
  expect(coverBlur(WITH_BLUR)).toBe(HASH)
  expect(coverWaitStyle(WITH_BLUR)).toEqual(thumbHashStyle(HASH))
  expect(coverWaitStyle(WITH_BLUR)?.backgroundImage).toMatch(/^url\("data:image\/png;base64,/)
})

it('has none for a cover nobody has read yet, or for anyone else’s address', () => {
  for (const url of [COVER, 'https://example.org/cover.jpg#n_gJ3Qx4eHCIiIioiIhoeIhwhwiH', null, undefined]) {
    expect(coverBlur(url)).toBeNull()
    expect(coverWaitStyle(url)).toBeUndefined()
  }
})

it('stays out of the addresses the browser asks for', () => {
  expect(smallCoverUrl(WITH_BLUR)).toBe('/api/v1/mediacover/7/cover-sm.jpg?v=42')
  expect(coverSrcSet(WITH_BLUR)).toBe(
    '/api/v1/mediacover/7/cover-sm.jpg?v=42 240w, /api/v1/mediacover/7/cover.jpg?v=42 400w',
  )
})
