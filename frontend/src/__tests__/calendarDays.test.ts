import { afterAll, beforeAll, describe, expect, it } from 'vitest'
import { cdp } from 'vitest/browser'
import { formatDate, formatDayRange } from '../format'

const setZone = (timezoneId: string) =>
  (cdp() as unknown as { send: (method: string, params: object) => Promise<unknown> }).send(
    'Emulation.setTimezoneOverride',
    { timezoneId },
  )

describe('dates west of Greenwich', () => {
  beforeAll(() => setZone('America/Los_Angeles'))
  afterAll(() => setZone(''))

  it('keeps a release window on the days the server named', () => {
    expect(new Date('2026-12-20T00:00:00Z').getDate()).toBe(19)
    expect(formatDayRange('2026-12-20T00:00:00Z', '2026-12-20T00:00:00Z')).toContain('20')
    expect(formatDayRange('2026-12-20T00:00:00Z', '2026-12-22T00:00:00Z')).not.toContain('19')
  })

  it('shows a window counted from a real moment on the days it is here', () => {
    expect(formatDayRange('2026-12-20T03:00:00Z', '2026-12-20T03:00:00Z')).toContain('19')
  })

  it('shows a real moment on the day it was here', () => {
    expect(formatDate('2026-12-20T03:00:00Z')).toContain('19')
  })
})
