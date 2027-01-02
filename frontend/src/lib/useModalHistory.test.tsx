import { act, useState, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { UNSAFE_createBrowserHistory, unstable_HistoryRouter as HistoryRouter, Link, useLocation, useNavigate, useSearchParams } from 'react-router-dom'
import { afterAll, afterEach, beforeEach, expect, it, vi } from 'vitest'
import { page } from 'vitest/browser'
import { Modal } from '../components/ui/Modal'
import { i18n } from '../i18n'
import { mindModalEntries } from './useModalHistory'

const startedAt = window.location.href
const history = UNSAFE_createBrowserHistory({ v5Compat: true })
mindModalEntries(history)

let host: HTMLElement
let root: Root
const settle = (ms = 100) => act(async () => new Promise((resolve) => setTimeout(resolve, ms)))

async function show(node: ReactNode) {
  await act(async () =>
    root.render(
      <MantineProvider env="test">
        <I18nProvider i18n={i18n}>
          <HistoryRouter history={history}>{node}</HistoryRouter>
        </I18nProvider>
      </MantineProvider>,
    ),
  )
  await settle()
}

beforeEach(async () => {
  await page.viewport(390, 844)
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
  history.push('/home')
  history.push('/library')
})
afterEach(async () => {
  await act(async () => root.unmount())
  await settle()
  host.remove()
})
afterAll(() => window.history.replaceState(null, '', startedAt))

const back = async () => {
  await act(async () => window.history.back())
  await settle()
}
const press = async (name: string) => {
  const el = [...document.querySelectorAll('button, a')].find((e) => e.textContent === name)
  if (!el) throw new Error(`No "${name}"`)
  await act(async () => el.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true })))
  await settle()
}
const isOpen = (title: string) => [...document.querySelectorAll('[role="dialog"]')].some((d) => d.textContent?.includes(title))
const entry = () => window.history.state as { modal?: string; idx: number }

/** Where the router stands and how often a page was drawn for a new place. */
const seen = vi.fn()
function Page() {
  const { pathname, search } = useLocation()
  seen(pathname + search)
  return <main data-at={pathname + search} />
}
const at = () => document.querySelector('main')?.getAttribute('data-at')

function Windows({ children }: { children?: ReactNode }) {
  const [lower, setLower] = useState(false)
  const [upper, setUpper] = useState(false)
  const navigate = useNavigate()
  const [, setParams] = useSearchParams()
  return (
    <>
      <Page />
      <button onClick={() => setLower(true)}>Open rules</button>
      <Modal opened={lower} onClose={() => setLower(false)} title="Rules">
        <button onClick={() => setUpper(true)}>Open rule</button>
        <Link to="/series/7">To the series</Link>
        <button
          onClick={() => {
            setLower(false)
            navigate('/series/8')
          }}
        >
          Open series
        </button>
        <button onClick={() => setParams({ q: 'salt' }, { replace: true })}>Filter</button>
        {children}
      </Modal>
      <Modal opened={upper} onClose={() => setUpper(false)} title="One rule">
        <input data-testid="name" type="text" />
        <button
          onClick={() => {
            setUpper(false)
            setLower(false)
          }}
        >
          Close both
        </button>
      </Modal>
    </>
  )
}

async function type(value: string) {
  const el = document.querySelector<HTMLInputElement>('[data-testid="name"]')!
  await act(async () => {
    el.focus()
    el.value = value
  })
}

it('closes the upper of two windows with Back, then the lower one, then leaves', async () => {
  await show(<Windows />)
  await press('Open rules')
  await press('Open rule')
  seen.mockClear()
  await back()
  expect(isOpen('One rule')).toBe(false)
  expect(isOpen('Rules')).toBe(true)
  await back()
  expect(isOpen('Rules')).toBe(false)
  expect(at()).toBe('/library')
  expect(new Set(seen.mock.calls.flat())).toEqual(new Set(seen.mock.calls.length ? ['/library'] : []))
  await back()
  expect(at()).toBe('/home')
})

it('asks on Back with typed text, without moving the address or the page', async () => {
  await show(<Windows />)
  await press('Open rules')
  await press('Open rule')
  await type('Salt')
  const before = entry()
  await back()
  expect(isOpen('Discard what you typed?')).toBe(true)
  expect(isOpen('One rule')).toBe(true)
  expect(isOpen('Rules')).toBe(true)
  expect(window.location.pathname).toBe('/library')
  expect(at()).toBe('/library')

  await press('Keep editing')
  expect(entry()).toEqual(before)

  await back()
  await press('Discard')
  expect(isOpen('One rule')).toBe(false)
  expect(isOpen('Rules')).toBe(true)
  await back()
  expect(isOpen('Rules')).toBe(false)
  expect(at()).toBe('/library')
  expect(entry().modal).toBeUndefined()
  await back()
  expect(at()).toBe('/home')
})

it('leaves no entry behind when two windows close together', async () => {
  await show(<Windows />)
  await press('Open rules')
  await press('Open rule')
  await press('Close both')
  expect(entry().modal).toBeUndefined()
  await back()
  expect(at()).toBe('/home')
})

it('goes from a link in a window back to the page the window was on in one step', async () => {
  await show(<Windows />)
  const { idx } = entry()
  await press('Open rules')
  await press('To the series')
  expect(at()).toBe('/series/7')
  expect(entry().idx).toBe(idx + 1)
  await back()
  expect(at()).toBe('/library')
  expect(entry().modal).toBeUndefined()
})

it('ends on the new page when a handler closes the window and goes somewhere at once', async () => {
  await show(<Windows />)
  await press('Open rules')
  await press('Open series')
  expect(at()).toBe('/series/8')
  expect(isOpen('Rules')).toBe(false)
  await settle(300)
  expect(at()).toBe('/series/8')
  await back()
  expect(at()).toBe('/library')
})

it('keeps a filter the page wrote into its address while a window lay over it', async () => {
  await show(<Windows />)
  await press('Open rules')
  await press('Filter')
  expect(at()).toBe('/library?q=salt')
  await back()
  expect(isOpen('Rules')).toBe(false)
  expect(at()).toBe('/library?q=salt')
  expect(window.location.search).toBe('?q=salt')
})

it('steps off the entries that a reload with open windows kept', async () => {
  const own = window.history.state as object
  window.history.pushState({ ...own, modal: 'a', modals: ['a'] }, '')
  window.history.pushState({ ...own, modal: 'b', modals: ['a', 'b'] }, '')
  mindModalEntries({ push: vi.fn(), replace: vi.fn(), go: vi.fn() })
  await settle()
  expect(window.history.state).toEqual(own)
  await back()
  expect(window.location.pathname).toBe('/home')
})

it('keeps the address the page had under a window when it is reloaded', async () => {
  const own = window.history.state as { idx: number }
  window.history.pushState({ ...own, modal: 'a', modals: ['a'] }, '', '/library?q=salt')
  mindModalEntries({ push: vi.fn(), replace: vi.fn(), go: vi.fn() })
  await settle()
  expect(window.location.search).toBe('?q=salt')
  expect(entry().idx).toBe(own.idx)
  expect(entry().modal).toBeUndefined()
})
