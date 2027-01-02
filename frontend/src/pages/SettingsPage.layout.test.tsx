import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { UNSAFE_createBrowserHistory, unstable_HistoryRouter as HistoryRouter } from 'react-router-dom'
import { afterAll, afterEach, beforeEach, expect, it, vi } from 'vitest'
import { page } from 'vitest/browser'
import { AppI18nProvider } from '../i18n-context'
import { i18n } from '../i18n'
import { mindModalEntries } from '../lib/useModalHistory'
import { downloadRecord, settingsServer } from './settings/testServer'

vi.mock('../auth/AuthProvider', () => ({
  AuthProvider: () => null,
  useAuth: () => ({ me: { isAdmin: true }, can: () => true }),
}))
// Downloads in sections, as a lane exports it beside the cards.
vi.mock('./settings/tabs/DownloadsTabSection', async (original) => {
  const { SettingsGroup, SettingsPlace } = await import('./settings/SettingsGroup')
  const { DownloadQueueSection, FlareSolverrCard, MadokamiCard } = await import('./settings/DownloadCards')
  return {
    ...(await original<object>()),
    Layout: ({ shown }: { shown: ReadonlySet<string> }) => (
      <>
        <output>{shown.size}</output>
        <SettingsGroup section="connections">
          <SettingsPlace entry="flaresolverr" as="page">
            <FlareSolverrCard />
          </SettingsPlace>
          <SettingsPlace entry="madokami" as="fold">
            <MadokamiCard />
          </SettingsPlace>
        </SettingsGroup>
        <SettingsGroup section="queue">
          <SettingsPlace entry="downloads" as="page">
            <DownloadQueueSection />
          </SettingsPlace>
        </SettingsGroup>
      </>
    ),
  }
})

import SettingsPage from './SettingsPage'

const startedAt = window.location.href
const history = UNSAFE_createBrowserHistory({ v5Compat: true })
mindModalEntries(history)

let host: HTMLElement
let root: Root
const settle = (ms = 100) => act(async () => new Promise((resolve) => setTimeout(resolve, ms)))
async function open(path: string) {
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
  // Until the tab's chunk is in there are placeholders.
  await vi.waitFor(
    () => {
      expect(host.querySelector('.settings-section, .settings-group')).not.toBeNull()
      expect(host.querySelector(':is(.settings-section, .settings-group)[aria-busy]')).toBeNull()
    },
    { timeout: 10_000 },
  )
  await settle(300)
}

beforeEach(async () => {
  await page.viewport(1280, 800)
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  settingsServer({
    '/settings/download': downloadRecord,
    '/settings/flaresolverr': { url: 'http://flare:8191' },
    '/settings/madokami': { username: 'reader', password: 'kept' },
    '/reader/used': { used: true, kavita: false },
  })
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
const press = async (selector: string, text: string) => {
  const el = [...document.querySelectorAll<HTMLElement>(selector)].find((e) => e.textContent?.startsWith(text) && inSight(e))
  if (!el) throw new Error(`No "${text}"`)
  await act(async () => el.click())
  await settle()
}
const typeIn = async (label: string, value: string) => {
  const of = [...host.querySelectorAll('label')].find((l) => l.textContent === label && inSight(l))!
  const el = document.getElementById(of.htmlFor) as HTMLInputElement
  await act(async () => {
    el.focus()
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(el, value)
    el.dispatchEvent(new Event('input', { bubbles: true }))
  })
}

it('draws the layout of a tab that has one, and one card after the other for the rest', async () => {
  await open('/settings?tab=downloads')
  expect(host.querySelectorAll('.settings-group')).toHaveLength(2)
  expect(host.querySelectorAll('.settings-entry')).toHaveLength(0)
  expect(Number(host.querySelector('output')!.textContent)).toBeGreaterThan(50)

  await press('[role="tab"]', 'Account')
  expect(host.querySelectorAll('.settings-group')).toHaveLength(0)
  expect(host.querySelector('.settings-entry#setting-sign-in')).not.toBeNull()
})

it('opens the page of the setting an address names, on a cold start as well', async () => {
  await open('/settings?s=smart-download')
  const anchor = [...host.querySelectorAll('[id="setting-smart-download"]')].filter(inSight)
  expect(anchor).toHaveLength(1)
  expect(anchor[0].classList.contains('settings-flash')).toBe(true)
  expect(window.location.search).toBe('?tab=downloads')
})

it('walks back from a page over its tab to the list on a phone', async () => {
  await page.viewport(390, 800)
  await open('/settings?tab=account')
  await act(async () => history.push('/settings'))
  await settle()
  const back = async () => {
    await act(async () => window.history.back())
    await settle(400)
  }
  await press('.settings-phone-row', 'Downloads')
  await vi.waitFor(() => expect(host.querySelector('.settings-group')).not.toBeNull())
  await press('.setting-row-open', 'FlareSolverr')
  expect([...host.querySelectorAll('.settings-group-page')].some(inSight)).toBe(true)
  await back()
  expect([...host.querySelectorAll('.settings-group-page')].some(inSight)).toBe(false)
  expect(host.querySelector('h1')?.textContent).toBe('Downloads')
  await back()
  expect([...host.querySelectorAll('.settings-phone-row')].filter(inSight)).toHaveLength(8)
})

it('names the sections in the index, and closes the page that is open in one', async () => {
  await open('/settings?tab=downloads')
  const names = [...host.querySelectorAll('.settings-index-link')].map((el) => el.textContent)
  expect(names).toEqual(['Sources', 'Connections', 'Queue', 'Quality and upgrades'])
  await press('.setting-row-open', 'FlareSolverr')
  await press('.settings-index-link', 'Connections')
  expect([...host.querySelectorAll('.settings-group-page')].some(inSight)).toBe(false)
})

it('asks for every card with typed text before the tab is left', async () => {
  await open('/settings?tab=downloads')
  await press('.setting-row-open', 'FlareSolverr')
  await typeIn('URL', 'http://other:8191')
  await act(async () => window.history.back())
  await settle()
  await press('.setting-row-open', 'Madokami')
  await typeIn('Username', 'someone')
  await press('.setting-row-open', 'Madokami')

  await press('[role="tab"]', 'Account')
  expect(document.body.textContent).toContain("2 things on this page aren't saved")
  await press('button', 'Keep editing')
  await press('.setting-row-open', 'Madokami')
  expect([...host.querySelectorAll('input')].map((el) => el.value)).toContain('someone')
})

it("asks before the browser's Back leaves for another page", async () => {
  history.push('/library?tab=downloads')
  await open('/settings?tab=downloads')
  await press('.setting-row-open', 'FlareSolverr')
  await typeIn('URL', 'http://other:8191')
  await act(async () => window.history.back())
  await settle()
  await act(async () => window.history.back())
  await settle(300)
  expect(window.location.pathname).toBe('/settings')
  await press('button', 'Discard changes')
  await settle(300)
  expect(window.location.pathname).toBe('/library')
})
