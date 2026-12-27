import { afterAll, beforeAll, describe, expect, it } from 'vitest'
import { cdp } from 'vitest/browser'
import { formatDayRange } from '../format'

const setZone = (timezoneId: string) =>
  (cdp() as unknown as { send: (method: string, params: object) => Promise<unknown> }).send(
    'Emulation.setTimezoneOverride',
    { timezoneId },
  )

// In a file of its own: the formatters are kept once made, with the zone they were made in.
describe('dates east of Greenwich', () => {
  beforeAll(() => setZone('Asia/Tokyo'))
  afterAll(() => setZone(''))

  it('shows a release window on the days it is here', () => {
    expect(formatDayRange('2026-12-19T20:00:00Z', '2026-12-19T20:00:00Z')).toContain('20')
    expect(formatDayRange('2026-12-20T00:00:00Z', '2026-12-20T00:00:00Z')).toContain('20')
  })
})
