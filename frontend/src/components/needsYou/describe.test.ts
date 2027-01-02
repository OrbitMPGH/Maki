import { beforeAll, describe, expect, it } from 'vitest'
import {
  failedCause,
  failedCauses,
  needsEntry,
  otherKinds,
  removeFailed,
  retryFailed,
  waitingCause,
} from '../../../.storybook/mocks/operations/needsYou'
import type { NeedsYouAction, NeedsYouEntry, NeedsYouKind } from '../../api/needsYou'
import { i18n } from '../../i18n'
import { CAUSES, describeNeedsYou, KINDS, type NeedsYouWords } from './describe'
import { linkLabel } from './links'

const words: NeedsYouWords = {
  source: (name) => (name === 'comick' ? 'ComicK' : name),
  render: (message) => i18n._(message),
  admin: true,
}
const NOW = new Date('2026-12-26T12:00:00').getTime()
const read = (entry: NeedsYouEntry) => describeNeedsYou(entry, words, NOW)
const labels = (entry: NeedsYouEntry) => read(entry).buttons.map((b) => b.label)

/** What a button must never be called, since it says nothing about what it does. */
const EMPTY_NAMES = ['Open', 'View', 'Fix']

beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

describe('describeNeedsYou', () => {
  const samples = [...failedCauses, ...otherKinds]

  it('has a sample for every kind and every cause', () => {
    expect(new Set(samples.map((e) => e.kind))).toEqual(new Set(Object.keys(KINDS)))
    expect(new Set([...failedCauses.map((e) => e.facts.cause), 'waiting'])).toEqual(new Set(Object.keys(CAUSES)))
  })

  it.each(samples.map((e) => [`${e.kind} ${String(e.facts.cause ?? '')}`, e] as const))('words %s', (_name, entry) => {
    const { title, reason, short, icon, buttons, tone } = read(entry)
    expect(title).not.toBe('')
    expect(title).not.toMatch(/undefined|null|NaN|\{|\berror\b|\bissue\b/i)
    expect(title).not.toBe('Something needs a look')
    expect(reason ?? '').not.toMatch(/undefined|null|NaN|\{|error\.|health\./)
    expect(short.split(' ').length).toBeLessThanOrEqual(3)
    expect(icon).toBeTruthy()
    expect(tone).toBe(entry.severity === 'blocked' ? 'danger' : 'warn')
    expect(buttons.length).toBeGreaterThan(0)
    expect(buttons).toHaveLength(entry.actions.length)
    for (const { label } of buttons) expect(EMPTY_NAMES).not.toContain(label)
  })

  it('draws a kind, a cause and a call it does not know', () => {
    const kind = read(needsEntry({ id: 'x', kind: 'moon-phase' as NeedsYouKind, area: 'health', actions: [], detail: 'Full' }))
    expect(kind.title).toBe('Something needs a look')
    expect(kind.reason).toBe('Full')
    expect(kind.buttons.map((b) => [b.label, b.action.args])).toEqual([['Go to Health', { path: '/health' }]])

    // Health doesn't open for them, so there is nothing to lead to.
    const odd = needsEntry({ id: 'x', kind: 'moon-phase' as NeedsYouKind, area: 'health', actions: [] })
    expect(describeNeedsYou(odd, { ...words, admin: false }, NOW).buttons).toEqual([])

    const cause = read(failedCause('sunspots', 'error.download.sunspots', 'comick', [retryFailed('error.download.sunspots', 'comick')]))
    expect(cause.title).toBe('12 downloads failed')

    const call = { code: 'queue.teleport', args: {}, permission: 'Admin' } as unknown as NeedsYouAction
    expect(labels(needsEntry({ id: 'y', kind: 'torrent-error', area: 'activity', actions: [call] }))).toEqual(['Go to Activity'])
  })

  it('does not call Kavita down when only its account is gone', () => {
    const gone = read(needsEntry({ id: 'kavita-down', kind: 'kavita-down', area: 'scrobble', actions: [], facts: { reason: 'health.check.kavitaAccountGone' } }))
    expect([gone.title, gone.short]).toEqual(["Kavita's reading counts for nobody", 'No Kavita account'])
    expect(gone.reason).toBe('The account chosen for it was deleted or disabled.')
  })

  it('counts in plurals', () => {
    const noPages = (count: number) =>
      failedCause('notDelivered', 'error.download.noPages', 'comick', [retryFailed('error.download.noPages', 'comick')], { count })
    expect(labels(noPages(12))).toEqual(['Retry 12 chapters'])
    expect(labels(noPages(1))).toEqual(['Retry'])
    expect(read(noPages(12)).reason).toBe('12 chapters of 3 series: The source returned no pages')

    const missing = (count: number) => ({ ...otherKinds.find((e) => e.kind === 'file-problem')!, count })
    expect(read(missing(1)).title).toBe('1 file is missing')
    expect(read(missing(3552)).title).toBe('3,552 files are missing')
    expect(labels(missing(3))).toEqual(['Look at 3 files'])
  })

  it('asks before the one call that takes something away, and before no other', () => {
    for (const entry of samples) {
      for (const { action, asks } of read(entry).buttons) expect(asks).toBe(action.code === 'queue.removeFailed')
    }
  })

  it('never offers a remove without a reason and a source', () => {
    const reason = 'error.download.disk'
    for (const action of [removeFailed(reason, null), removeFailed(reason, ''), removeFailed('', 'comick')]) {
      const { buttons } = read(failedCause('cantWrite', reason, null, [retryFailed(reason, null), action]))
      expect(buttons.map((b) => b.action.code)).toEqual(['queue.retryFailed'])
    }
  })

  it('names the step for FlareSolverr after its state, and not when only the second step is left', () => {
    expect(labels(failedCauses[0])).toEqual(['Set up FlareSolverr', 'Remove from queue'])
    expect(labels(failedCauses[1])).toEqual(['Check FlareSolverr'])
    expect(labels({ ...failedCauses[0], actions: [failedCauses[0].actions[1]] })).toEqual(['Remove from queue'])
  })

  it('says when Maki tries again, in grey and with nothing to press', () => {
    const at = new Date(NOW + 140 * 60_000)
    const text = read({ ...waitingCause('comick', 0), retryAt: at.toISOString() })
    expect(text.title).toBe(`ComicK: Maki tries again at ${new Intl.DateTimeFormat('en', { timeStyle: 'short' }).format(at)}`.replace(/\s(?=[AP]M$)/, '\u00a0'))
    expect(text.tone).toBe('neutral')
    expect(text.buttons).toEqual([])
    expect(read({ ...waitingCause('comick', 0), retryAt: new Date(NOW - 1000).toISOString() }).title).toBe('ComicK: Maki tries again soon')
  })

  it('leads to a series when a tracker lost several', () => {
    const gone = otherKinds.find((e) => e.kind === 'tracker-entry-gone')!
    const several = read({ ...gone, count: 3, actions: [{ code: 'open', args: { path: '/scrobble' }, permission: 'UseTrackers' }] })
    expect(several.buttons[0]).toMatchObject({ label: 'Open the first one', action: { args: { path: '/series/2' } } })
  })

  it('says the series once when the release starts with it', () => {
    const entry = (release: string) =>
      failedCause('filesDiffer', 'error.download.directContentsDiffer', 'torrent', [removeFailed('error.download.directContentsDiffer', 'torrent')], {
        count: 1,
        examples: [{ seriesId: 2, title: 'The Salt Archive', coverUrl: null }],
        facts: { cause: 'filesDiffer', reason: 'error.download.directContentsDiffer', source: 'torrent', series: 1, releases: true, release },
      })
    expect(read(entry('the salt archive v05')).reason).toMatch(/^the salt archive v05/)
    expect(read(entry('Salt v05')).reason).toMatch(/^The Salt Archive, Salt v05/)
  })
})

describe('linkLabel', () => {
  const name = (path: string) => i18n._(linkLabel(path))

  it('names the place', () => {
    expect(name('/settings?tab=library&s=root-folders')).toBe('Open folder settings')
    expect(name('/settings?tab=downloads&s=sources&sources=edit:custom')).toBe('Open source settings')
    expect(name('/health?tab=repairs')).toBe('Show the repairs')
    expect(name('/activity#queue')).toBe('Show in queue')
    expect(name('/series/12')).toBe('Open series')
  })

  it('says something for an address it does not know', () => {
    for (const path of ['/settings', '/settings?tab=moon', '/settings?s=constructor', '/somewhere/else', '']) {
      expect(EMPTY_NAMES).not.toContain(name(path))
      expect(name(path)).not.toBe('')
    }
  })
})
