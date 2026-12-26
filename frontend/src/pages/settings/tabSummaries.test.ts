import { beforeAll, describe, expect, it } from 'vitest'
import { A11Y_DEFAULTS } from '../../lib/a11yPrefs'
import { i18n } from '../../i18n'
import { contrastSummary, controlsSummary, motionSummary, notificationSummary, seriesPageSummary, textSummary } from './preferenceSummaries'
import {
  askChoice,
  askSettings,
  kavitaSummary,
  offlineSummary,
  scoresSummary,
  shortcutsSummary,
  stoppedSummary,
  trackingSummary,
  zoneCity,
} from './readingSummaries'

beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

describe('the closed rows of Preferences', () => {
  it('say how much moves', () => {
    const all = { asked: false, reduced: false, transitions: true, covers: true }
    expect(motionSummary(all)).toBe('Full')
    expect(motionSummary({ ...all, asked: true })).toBe('Full')
    expect(motionSummary({ ...all, reduced: true })).toBe('Reduced')
    expect(motionSummary({ ...all, reduced: true, asked: true })).toBe('Your device asks for less')
    expect(motionSummary({ ...all, covers: false })).toBe('Partly off')
    expect(motionSummary({ ...all, transitions: false })).toBe('Partly off')
  })

  it('name what the series page shows', () => {
    expect(seriesPageSummary({ related: true, similar: true, fullWidth: false })).toBe('Related series and More like this')
    expect(seriesPageSummary({ related: false, similar: true, fullWidth: true })).toBe('More like this, full width')
    expect(seriesPageSummary({ related: false, similar: false, fullWidth: false })).toBe('Neither shown')
  })

  it('name every accessibility choice that is not the default', () => {
    expect(textSummary(A11Y_DEFAULTS)).toBe('100%')
    expect(textSummary({ ...A11Y_DEFAULTS, textScale: 150, readableFont: true, wideSpacing: true })).toBe('150%, readable font, and wider spacing')
    expect(contrastSummary(A11Y_DEFAULTS)).toBe('Match system')
    expect(contrastSummary({ ...A11Y_DEFAULTS, contrast: 'off' })).toBe('High contrast off')
    expect(contrastSummary({ ...A11Y_DEFAULTS, contrast: 'on', palette: 'blueyellow', transparency: 'reduce' })).toBe(
      'High contrast, Blue-yellow palette, and Less transparency',
    )
    expect(controlsSummary(A11Y_DEFAULTS)).toBe('Standard')
    expect(controlsSummary({ ...A11Y_DEFAULTS, underlineLinks: true, toastTiming: 'longer' })).toBe('Underlined links and Popups stay longer')
  })

  it('count the events, and leave push out until it is known', () => {
    expect(notificationSummary({ bell: 18, total: 22, push: 2 })).toBe('Bell 18 of 22, push 2')
    expect(notificationSummary({ bell: 18, total: 22, push: 0 })).toBe('Bell 18 of 22, push off')
    expect(notificationSummary({ bell: 18, total: 22, push: undefined })).toBe('Bell 18 of 22')
  })
})

describe('the closed rows of Reading', () => {
  it('count the keys that changed', () => {
    expect([0, 1, 3].map(shortcutsSummary)).toEqual(['Every key is the default', '1 changed', '3 changed'])
  })

  it('say where the reading day ends', () => {
    expect(zoneCity('America/Argentina/Buenos_Aires')).toBe('Buenos Aires')
    expect(['UTC', '', 'Etc/GMT+3'].map(zoneCity)).toEqual([null, null, null])
    expect(trackingSummary({ showStreaks: true, timeZone: 'Europe/Stockholm' })).toBe(
      'Streaks shown. Your reading day ends at midnight in Stockholm.',
    )
    expect(trackingSummary({ showStreaks: false, timeZone: 'UTC' })).toBe('Streaks hidden. Your reading day ends at midnight UTC.')
  })

  it('say what happens to a series left alone', () => {
    expect(stoppedSummary({ autoHoldDays: null, autoDropDays: null })).toBe('Leave it as it is')
    expect(stoppedSummary({ autoHoldDays: 1, autoDropDays: null })).toBe('On hold after 1 day')
    expect(stoppedSummary({ autoHoldDays: null, autoDropDays: 90 })).toBe('Dropped after 90 days')
    expect(stoppedSummary({ autoHoldDays: 30, autoDropDays: 90 })).toBe('On hold after 30 days, dropped after 90 days')
  })

  it('name how scores are given', () => {
    expect(scoresSummary('whole', [])).toBe('Whole numbers, no breakdown')
    expect(scoresSummary('decimal', ['Art', 'Story'])).toBe('One decimal, Art and Story')
  })

  it('name the way Kavita marks go, or what is in the way', () => {
    expect(kavitaSummary({ push: true, pull: true, live: 'Connected' })).toBe('Marks go both ways')
    expect(kavitaSummary({ push: true, pull: false, live: undefined })).toBe('Marks sent to Kavita')
    expect(kavitaSummary({ push: false, pull: true, live: 'Connecting' })).toBe('Marks taken from Kavita')
    expect(kavitaSummary({ push: false, pull: false, live: 'Unreachable' })).toBe('Off')
    expect(kavitaSummary({ push: true, pull: true, live: 'Unreachable' })).toBe("Can't reach Kavita")
    expect(kavitaSummary({ push: true, pull: true, live: 'NotAdmin' })).toBe("Needs a Kavita admin's key")
  })

  it('count what is on this device', () => {
    const saved = { bytes: 1024 * 1024, state: 'saved' } as const
    expect(offlineSummary([])).toBe('Nothing saved')
    expect(offlineSummary([{ bytes: 0, state: 'error' }])).toBe('Nothing saved')
    expect(offlineSummary([saved])).toMatch(/^1 chapter, 1/)
    expect(offlineSummary([saved, { ...saved, state: 'stale' }])).toMatch(/^2 chapters, 2/)
  })
})

describe('the one question of Ask how a series is going', () => {
  const states = [
    { enabled: true, volumes: true },
    { enabled: true, volumes: false },
    { enabled: false, volumes: true },
    { enabled: false, volumes: false },
  ]

  it('reads every pair of the two stored switches', () => {
    expect(states.map(askChoice)).toEqual(['volumes', 'sometimes', 'never', 'never'])
  })

  it.each(states)('stores what is chosen, and Never keeps the second switch: %o', (stored) => {
    expect(askSettings('never', stored)).toEqual({ enabled: false, volumes: stored.volumes })
    expect(askSettings('sometimes', stored)).toEqual({ enabled: true, volumes: false })
    expect(askSettings('volumes', stored)).toEqual({ enabled: true, volumes: true })
  })
})
