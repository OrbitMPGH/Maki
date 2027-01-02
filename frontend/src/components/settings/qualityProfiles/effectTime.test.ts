import { i18n } from '@lingui/core'
import { beforeAll, expect, it } from 'vitest'
import { effectTime } from './effectTime'

beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

it('says how long the files take in the unit that fits', () => {
  expect(effectTime(1, 25)).toBe('1 night')
  expect(effectTime(26, 25)).toBe('2 nights')
  expect(effectTime(325, 25)).toBe('13 nights')
  expect(effectTime(326, 25)).toBe('2 weeks')
  expect(effectTime(1763, 25)).toBe('10 weeks')
  expect(effectTime(9000, 25)).toBe('12 months')
})
