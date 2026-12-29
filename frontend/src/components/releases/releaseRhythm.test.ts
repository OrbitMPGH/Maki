import { describe, expect, it } from 'vitest'
import type { CadenceState, ReleaseDayDto } from '../../api/releases'
import { releaseRhythm } from './releaseRhythm'

const NOW = new Date(2026, 11, 28, 12).getTime()
const daysOn = (...ago: number[]): ReleaseDayDto[] =>
  ago.map((days) => ({ at: new Date(Date.UTC(2026, 11, 28 - days)).toISOString(), label: null, chapters: 1 }))
const rhythmOf = (state: CadenceState, ...ago: number[]) =>
  releaseRhythm({ state, releases: daysOn(...ago), lastRelease: null, refreshing: true, lastCheckAt: null }, NOW)

describe('releaseRhythm', () => {
  it('calls chapters close together with pauses between them bursts', () => {
    expect(rhythmOf('Irregular', 118, 116, 114, 82, 81, 78, 47, 45, 43, 16, 14, 12)).toEqual({ kind: 'bursts', longest: 32 })
  })

  it('calls gaps of every length uneven', () => {
    expect(rhythmOf('Irregular', 100, 88, 79, 60, 57, 38, 26, 6)).toEqual({ kind: 'uneven', shortest: 3, longest: 20 })
  })

  it('says how long it has been quiet', () => {
    expect(rhythmOf('Irregular', 300, 293, 286, 280)).toEqual({ kind: 'quiet', unit: 'months', count: 9 })
    expect(rhythmOf('Stalled', 58, 50, 44, 40)).toEqual({ kind: 'quiet', unit: 'days', count: 40 })
    expect(rhythmOf('Stalled', 2600)).toEqual({ kind: 'quiet', unit: 'years', count: 7 })
  })

  it('does not call a slow series quiet before its usual gap is long over', () => {
    expect(rhythmOf('Irregular', 330, 240, 150, 70).kind).toBe('uneven')
  })

  it('does not call a series quiet that nothing looks at', () => {
    const outlook = { state: 'Irregular', releases: daysOn(121, 114, 107, 100), lastRelease: null, refreshing: false } as const
    expect(releaseRhythm({ ...outlook, lastCheckAt: daysOn(98)[0].at }, NOW)).toEqual({ kind: 'unseen' })
    expect(releaseRhythm({ ...outlook, state: 'Stalled', lastCheckAt: null }, NOW)).toEqual({ kind: 'unseen' })
    expect(releaseRhythm({ ...outlook, lastCheckAt: daysOn(20)[0].at }, NOW)).toEqual({ kind: 'quiet', unit: 'months', count: 2 })
  })

  it('claims nothing from too few days, or from none', () => {
    expect(rhythmOf('Unknown', 10, 3)).toEqual({ kind: 'fewDays' })
    expect(rhythmOf('Unknown')).toEqual({ kind: 'noDays' })
  })
})
