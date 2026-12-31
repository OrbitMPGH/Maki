import { describe, expect, it } from 'vitest'
import type { TrackerStanding } from '../api/hooks'
import { isOwnTracker, mainLineTrackers, trackerState } from './trackerState'

const NOW = new Date('2026-12-28T12:00:00Z').getTime()
const LATER = '2026-12-28T14:20:00Z'

const connection = (patch: Partial<Parameters<typeof trackerState>[0]> = {}) => ({
  service: 'mal',
  configured: true,
  connected: true,
  oAuth: true,
  savedDetails: true,
  backOffUntil: null,
  syncReading: true,
  ...patch,
})

const standing = (patch: Partial<TrackerStanding> = {}): TrackerStanding => ({
  service: 'mal',
  total: 86,
  inStep: 86,
  toSend: 0,
  failed: 0,
  notFound: 0,
  lastSentAt: null,
  ...patch,
})

const kind = (c: Partial<Parameters<typeof trackerState>[0]>, s?: Partial<TrackerStanding>) =>
  trackerState(connection(c), standing(s), NOW).kind

describe('trackerState', () => {
  it('names the worst of what is true', () => {
    expect(kind({})).toBe('in-step')
    expect(kind({}, { toSend: 3 })).toBe('to-send')
    expect(kind({ backOffUntil: LATER }, { toSend: 3 })).toBe('busy')
    expect(kind({ backOffUntil: LATER }, { toSend: 3, notFound: 2 })).toBe('not-found')
    expect(kind({ backOffUntil: LATER }, { failed: 1, notFound: 2 })).toBe('failed')
    expect(kind({ connected: false }, { failed: 1, notFound: 2 })).toBe('signed-out')
  })
  it('tells a sign-in that ended from details the site refuses', () => {
    expect(kind({ connected: false, oAuth: false })).toBe('refused')
  })
  it('is busy, not signed out, while the site refuses every call', () => {
    expect(kind({ connected: false, backOffUntil: LATER })).toBe('busy')
    expect(kind({ connected: false, backOffUntil: '2026-12-28T11:59:00Z' })).toBe('signed-out')
  })
  it('claims nothing where nothing is counted', () => {
    expect(kind({ syncReading: false }, { total: 0, inStep: 0 })).toBe('off')
    expect(kind({}, { total: 0, inStep: 0 })).toBe('nothing')
    expect(trackerState(connection(), undefined, NOW).kind).toBe('pending')
  })
})

it('gives a card to what is connected or was, and to Kavita once it is set up', () => {
  expect(isOwnTracker(connection())).toBe(true)
  expect(isOwnTracker(connection({ connected: false }))).toBe(true)
  expect(isOwnTracker(connection({ connected: false, savedDetails: false }))).toBe(false)
  expect(isOwnTracker(connection({ connected: false, configured: false }))).toBe(false)
  expect(isOwnTracker(connection({ service: 'kavita', connected: false, savedDetails: null }))).toBe(true)
  expect(isOwnTracker(connection({ service: 'kavita', connected: false, configured: false, savedDetails: null }))).toBe(false)
})

describe('mainLineTrackers', () => {
  const own = ['mal', 'anilist', 'kitsu']

  it('leaves out a tracker that has a line of its own', () => {
    const { services, without } = mainLineTrackers(own, { main: ['anilist'], others: ['mal'], failed: ['kitsu'] })
    expect(services).toEqual(['anilist'])
    expect(without.size).toBe(0)
  })

  it('leaves out one that failed after an earlier chapter went through', () => {
    expect(mainLineTrackers(own, { main: ['anilist', 'kitsu'], others: [], failed: ['kitsu'] }).services).toEqual(['mal', 'anilist'])
  })

  it('keeps one that got nothing, pale, and one that is gone but got it', () => {
    const { services, without } = mainLineTrackers(own, { main: ['anilist', 'mangabaka'], others: [], failed: [] })
    expect(services).toEqual(['mal', 'anilist', 'kitsu', 'mangabaka'])
    expect([...without]).toEqual(['mal', 'kitsu'])
  })
})
