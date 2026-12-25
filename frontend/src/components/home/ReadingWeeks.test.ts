import { i18n } from '@lingui/core'
import { beforeAll, describe, expect, it } from 'vitest'
import { glanceTime } from './ReadingWeeks'

const minutes = (h: number, m = 0) => (h * 60 + m) * 60

describe('glanceTime', () => {
  beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

  it('keeps the minutes under ten hours', () => {
    expect(glanceTime(minutes(9, 20))).toBe('9h 20m')
    expect(glanceTime(30)).toBe('<1m')
  })

  it('rounds to whole hours from ten up', () => {
    expect(glanceTime(minutes(10, 12))).toBe('10h')
    expect(glanceTime(minutes(32, 57))).toBe('33h')
  })
})
