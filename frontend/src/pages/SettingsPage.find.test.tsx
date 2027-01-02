import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { UNSAFE_createBrowserHistory, unstable_HistoryRouter as HistoryRouter } from 'react-router-dom'
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { page } from 'vitest/browser'
import { progressSettings, progressSummary, rootFolders } from '../../.storybook/mocks/settings/data'
import { AppI18nProvider } from '../i18n-context'
import { i18n } from '../i18n'
import { mindModalEntries } from '../lib/useModalHistory'
import { warmAllSettingsTabs } from './settings/tabChunks'
import { downloadRecord, settingsServer } from './settings/testServer'

const who = vi.hoisted(() => ({ isAdmin: true }))
vi.mock('../auth/AuthProvider', () => ({
  AuthProvider: () => null,
  useAuth: () => ({ me: { isAdmin: who.isAdmin, userName: 'noa' }, can: () => who.isAdmin }),
}))
// It needs the app's theme, which none of these tests is about.
vi.mock('../components/AppearancePicker', () => ({ GroundTiles: () => null, AccentSwatches: () => null }))

import SettingsPage from './SettingsPage'

const startedAt = window.location.href
const history = UNSAFE_createBrowserHistory({ v5Compat: true })
mindModalEntries(history)

const records = () => ({
  '/settings/download': downloadRecord,
  '/settings/ui': {
    startPage: 'library',
    homeLayout: {},
    seriesSections: { related: true, similar: false },
    titleLanguage: 'ja',
    language: '',
    cardProgress: 'reading',
  },
  '/settings/rating-prompts': { enabled: true, volumes: true },
  '/settings/monitoring': { defaultMode: 'Future', unmonitorSpecials: true, skipChapterZero: false },
  '/settings/scrobble': { isAdmin: true, intervalMinutes: 45, planToRead: false, kitsuEmail: 'reader@example.com' },
  '/settings/loginnames': { visible: false },
  '/settings/usermode': { singleUser: false, available: true },
  '/settings/updates': { checkForUpdates: true },
  '/settings/flaresolverr': { url: 'http://flare:8191' },
  '/settings/madokami': { username: 'reader', password: 'kept' },
  '/reader/used': { used: true, kavita: false },
  '/account/apikeys': [],
  '/account/mint-proof': { needsPassword: true, signInStale: false },
  '/users': [],
})

let host: HTMLElement
let root: Root
let server: ReturnType<typeof settingsServer>
const settle = (ms = 100) => act(async () => new Promise((resolve) => setTimeout(resolve, ms)))
const until = async (check: () => void) => {
  await act(async () => vi.waitFor(check, { timeout: 10_000, interval: 50 }))
}

async function open(path: string) {
  await act(async () => root.unmount())
  await settle()
  root = createRoot(host)
  history.push(path)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () =>
    root.render(
      <MantineProvider env="test">
        <I18nProvider i18n={i18n}>
          <QueryClientProvider client={client}>
            <AppI18nProvider>
              <HistoryRouter history={history}>
                <SettingsPage />
              </HistoryRouter>
            </AppI18nProvider>
          </QueryClientProvider>
        </I18nProvider>
      </MantineProvider>,
    ),
  )
  await until(() => expect(host.querySelector(':is(.settings-section, .settings-group)[aria-busy]')).toBeNull())
  await settle(300)
}

// The first import of all the cards takes a while.
beforeAll(async () => void (await warmAllSettingsTabs()), 60_000)
beforeEach(async () => {
  await page.viewport(1280, 800)
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  who.isAdmin = true
  server = settingsServer(records())
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  await settle()
  host.remove()
  vi.unstubAllGlobals()
})
afterAll(() => window.history.replaceState(null, '', startedAt))

const inSight = (el: Element) => el.closest('[hidden], [inert]') === null && el.getClientRects().length > 0
const all = (selector: string) => [...document.querySelectorAll<HTMLElement>(selector)].filter(inSight)
/** The visible row with this label. */
const row = (label: string) => {
  const found = all('.setting-row').find((r) => r.querySelector('.setting-row-label')?.textContent?.startsWith(label))
  if (!found) throw new Error(`No row "${label}"`)
  return found
}
const button = (name: string) => {
  const found = all('button').find((b) => b.textContent?.startsWith(name))
  if (!found) throw new Error(`No button "${name}"`)
  return found
}
const press = async (el: HTMLElement) => {
  await act(async () => el.click())
  await settle()
}
const type = async (el: HTMLInputElement, value: string) => {
  await act(async () => {
    el.focus()
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(el, value)
    el.dispatchEvent(new Event('input', { bubbles: true }))
  })
  await settle(400)
}
const radio = (label: string) => {
  const found = [...document.querySelectorAll<HTMLInputElement>('input[type="radio"]')].find(
    (el) => el.closest('[inert], [hidden]') === null && el.labels?.[0]?.textContent === label,
  )
  if (!found) throw new Error(`No choice "${label}"`)
  return found
}
const findField = () => all('.settings-find-field input')[0] as HTMLInputElement
const key = async (el: Element, name: string) => {
  await act(async () => el.dispatchEvent(new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true })))
  await settle()
}
const cards = () => all('.settings-find-card').map((el) => el.id.slice('setting-'.length))
const results = () => host.querySelector('.settings-find')
const tab = () => all('[role="tab"][aria-selected="true"]')[0]?.textContent

/** Types into the stray limit, on the page a link or a search opened. */
async function typeStrayLimit(value: string) {
  await until(() => expect(row('Stray chapter limit')).toBeTruthy())
  const strayField = () => row('Stray chapter limit').querySelector('input')!
  await until(() => expect(strayField().value).toBe('33'))
  const field = strayField()
  await type(field, value)
  return field
}

describe('a setting changed in Find is saved as on its own card', () => {
  // One card of each tab. Account has nothing that saves by itself.
  it.each([
    ['series-page', 'series page', 'Related series', '/settings/ui'],
    ['rating-prompts', 'rating prompts', 'Ask how a series is going', '/settings/rating-prompts'],
    ['skip-chapter-zero', 'chapter 0', 'Skip chapter 0', '/settings/monitoring'],
    ['volume-first', 'volume releases first', 'Look for volume releases first', '/settings/download'],
    ['scrobbling', 'trackers', 'Add unread series as plan-to-read', '/settings/scrobble', 'Send updates'],
    ['login-names', 'login names', 'Show login names to everyone', '/settings/loginnames'],
    ['updates', 'updates', 'Check for updates', '/settings/updates'],
  ])('%s', async (id, query, label, path, onPage = '') => {
    const flip = async () => {
      if (onPage) {
        await until(() => expect(row(onPage)).toBeTruthy())
        await press(row(onPage).querySelector('.setting-row-open')!)
      }
      await until(() => expect(row(label).querySelector<HTMLInputElement>('input')!.disabled).toBe(false))
      await press(row(label).querySelector('input')!)
      await until(() => expect(server.sent).toHaveLength(1))
      return server.sent[0]
    }
    await open(`/settings?s=${id}`)
    const own = await flip()
    expect(own.path).toBe(path)

    server = settingsServer(records())
    await open(`/settings?find=${encodeURIComponent(query)}`)
    expect(results()).not.toBeNull()
    const whole = all('.settings-find-all')[0]
    if (whole) await press(whole)
    expect(await flip()).toEqual(own)
  })

  it('with a Save, and only the field that changed', async () => {
    const save = async () => {
      await typeStrayLimit('44')
      expect(server.sent).toHaveLength(0)
      await press(button('Save'))
      await until(() => expect(server.sent).toHaveLength(1))
      return server.sent[0]
    }
    await open('/settings?s=stray-chapters')
    const own = await save()
    expect(own).toEqual({ path: '/settings/download', body: { ...downloadRecord, strayChapterLimit: 44 } })

    server = settingsServer(records())
    await open('/settings?find=stray')
    expect(cards()).toEqual(['downloads'])
    expect(await save()).toEqual(own)
  })

  it('and Undo puts the old value back', async () => {
    await open('/settings?find=login%20names')
    const control = () => row('Show login names').querySelector<HTMLInputElement>('input')!
    await until(() => expect(control().disabled).toBe(false))
    await press(control())
    await until(() => expect(control().checked).toBe(true))
    await until(() => expect(button('Undo')).toBeTruthy())
    await press(button('Undo'))
    await until(() => expect(server.sent.map((s) => s.body)).toEqual([{ visible: true }, { visible: false }]))
    expect(control().checked).toBe(false)
  })

  it('and a save the server refuses says why in the row', async () => {
    server.refuse('/settings/loginnames', 'Only one admin may change this.')
    await open('/settings?find=login%20names')
    const control = () => row('Show login names').querySelector<HTMLInputElement>('input')!
    await until(() => expect(control().disabled).toBe(false))
    await press(control())
    await until(() => expect(row('Show login names').textContent).toContain('Only one admin may change this.'))
    expect(control().checked).toBe(false)
  })
})

describe('what someone typed in a card is never lost to a search', () => {
  it('keeps the card and the text when something else is looked for', async () => {
    await open('/settings?find=stray')
    const typed = await typeStrayLimit('44')
    await type(findField(), 'language')
    expect(cards()[0]).toBe('downloads')
    expect(cards()).toContain('language')
    expect(results()!.textContent).toContain('Not saved yet')
    expect(typed.isConnected).toBe(true)
    expect(typed.value).toBe('44')

    // Emptied, the field leaves the card that isn't saved.
    await type(findField(), '')
    expect(cards()).toEqual(['downloads'])
    expect(typed.value).toBe('44')
    await press(button('Save'))
    await until(() => expect(server.sent).toHaveLength(1))
    await until(() => expect(results()).toBeNull())
    expect(server.sent[0].body).toEqual({ ...downloadRecord, strayChapterLimit: 44 })
  })

  it('asks before Find is left, by Escape and by a tab', async () => {
    await open('/settings?tab=reading&find=stray')
    const typed = await typeStrayLimit('44')
    await act(async () => findField().focus())
    await key(findField(), 'Escape')
    expect(document.body.textContent).toContain("Something on this page isn't saved")
    await press(button('Keep editing'))
    expect(typed.value).toBe('44')
    expect(findField().value).toBe('stray')

    await press(all('[role="tab"]').find((el) => el.textContent?.startsWith('Account'))!)
    expect(document.body.textContent).toContain("Something on this page isn't saved")
    await press(button('Discard changes'))
    await until(() => expect(results()).toBeNull())
    expect(tab()).toBe('Account')
    expect(findField().value).toBe('')
  })

  it('leaves a tab with unsaved text as it is, and searches once that is saved', async () => {
    await open('/settings?s=stray-chapters')
    const typed = await typeStrayLimit('44')
    await type(findField(), 'login names')
    expect(findField().value).toBe('login names')
    expect(results()).toBeNull()
    expect(typed.isConnected).toBe(true)
    expect(typed.value).toBe('44')
    expect(host.textContent).toContain('Save or discard your changes to see results')

    await press(button('Save'))
    await until(() => expect(cards()).toEqual(['users']))
  })

  it('leads back to a goal that is half made, and a period alone counts', async () => {
    server = settingsServer({
      ...records(),
      '/progress/settings': progressSettings,
      '/progress/summary': { ...progressSummary, goals: [] },
    })
    await open('/settings?tab=reading')
    await press(button('Add a goal'))
    await press(radio('Every week'))
    await press(all('.settings-page-head .drill-back')[0])
    expect(button('Add a goal').textContent).toContain('Not saved')

    await type(findField(), 'login names')
    expect(results()).toBeNull()
    await press(button('Progress & achievements'))
    await until(() => expect(radio('Every week').checked).toBe(true))
    await press(button('Discard'))
    await until(() => expect(cards()).toEqual(['users']))
  })

  it('does not hold a goal that can no longer be set', async () => {
    server = settingsServer({
      ...records(),
      '/progress/settings': progressSettings,
      '/progress/summary': { ...progressSummary, goals: [] },
    })
    await open('/settings?tab=reading')
    await press(button('Add a goal'))
    await press(radio('Every week'))
    await press(all('.settings-page-head .drill-back')[0])
    await press(all('input[role="switch"]').find((el) => el.closest('.setting-row')?.textContent?.startsWith('Track progress'))!)
    await until(() => expect(button('Add a goal').textContent).toContain('Needs progress tracking'))
    await type(findField(), 'login names')
    await until(() => expect(cards()).toEqual(['users']))
  })

  it('says where the path of a new root folder waits, and leads back to it', async () => {
    server = settingsServer({ ...records(), '/rootfolder': rootFolders })
    await open('/settings?tab=library')
    await press(button('Add folder'))
    const path = () => all('.settings-group-page input')[0] as HTMLInputElement
    await type(path(), '/library/new')
    await press(all('.settings-page-head .drill-back')[0])
    expect(all('#section-folders .save-control-hint').map((el) => el.textContent)).toContain('Not saved')

    await type(findField(), 'login names')
    expect(results()).toBeNull()
    await press(button('Root folders'))
    await until(() => expect(document.activeElement).toBe(path()))
    expect(path().value).toBe('/library/new')
  })

  it('keeps a new API key on screen until its button is pressed', async () => {
    server.answer('/account/apikeys', { key: { id: 4, name: 'phone', prefix: 'mk_1', scope: 'Full', createdAt: '2026-01-01T00:00:00Z' }, secret: 'mk_shown_once' })
    await open('/settings?find=api%20keys')
    await press(button('New key'))
    await type(all('.settings-section input')[0] as HTMLInputElement, 'phone')
    await press(button('Create'))
    await until(() => expect(document.body.textContent).toContain('mk_shown_once'))
    await type(host.querySelector<HTMLInputElement>('.settings-find-field input')!, 'language')
    expect(document.body.textContent).toContain('mk_shown_once')
  })
})

it('a member finds no setting of the admins, not by its search words either', async () => {
  who.isAdmin = false
  await open('/settings?find=flaresolverr')
  expect(cards()).toEqual([])
  expect(host.textContent).toContain('No setting called “flaresolverr”')
  for (const words of ['cloudflare', 'stray', 'prowlarr', 'single-user']) {
    await type(findField(), words)
    expect(cards(), words).toEqual([])
  }
  expect(all('[role="tab"]').map((el) => el.textContent)).not.toContain('Downloads')
})

it('brings the tab back on Escape, and the search on Back', async () => {
  await open('/settings?tab=system')
  await key(document.body, '/')
  expect(document.activeElement).toBe(findField())
  await type(findField(), 'login names')
  await until(() => expect(new URLSearchParams(window.location.search).get('find')).toBe('login names'))
  expect(all('[role="tab"]').find((el) => el.textContent?.startsWith('Users'))?.textContent).toBe('Users & security1')
  await press(all('[role="tab"]').find((el) => el.textContent?.startsWith('Account'))!)
  expect(tab()).toBe('Account')
  await act(async () => window.history.back())
  await settle(300)
  expect(cards()).toEqual(['users'])
  await key(findField(), 'Escape')
  await settle(300)
  expect(tab()).toBe('System')
  expect(window.location.search).toBe('?tab=system')
})

it('opens on the list on a phone, and Back walks page, tab, list', async () => {
  await page.viewport(390, 800)
  await open('/settings')
  const rows = () => all('.settings-phone-row')
  expect(rows().map((el) => el.dataset.tab)).toEqual([
    'account', 'preferences', 'reading', 'library', 'downloads', 'integrations', 'users', 'system',
  ])
  expect(host.querySelector('.settings-section')).toBeNull()

  await press(rows()[4])
  expect(host.querySelector('h1')?.textContent).toBe('Downloads')
  expect(window.location.search).toBe('?tab=downloads')
  await act(async () => window.history.back())
  await settle(300)
  expect(rows()).toHaveLength(8)
  expect(document.activeElement).toBe(rows()[4])

  // Wider, the first tab stands there; narrower again, it stays.
  await act(async () => page.viewport(1280, 800))
  await settle(300)
  expect(tab()).toBe('Account')
  await act(async () => page.viewport(390, 800))
  await settle(300)
  expect(host.querySelector('h1')?.textContent).toBe('Account')
  await press(all('.settings-head-back')[0])
  expect(rows()).toHaveLength(8)
})

it('shows a member on a phone no empty panel', async () => {
  who.isAdmin = false
  await page.viewport(390, 800)
  await open('/settings')
  expect(all('.settings-phone-row').map((el) => el.dataset.tab)).toEqual(['account', 'preferences', 'reading'])
  expect(all('.settings-phone-group')).toHaveLength(1)
})
