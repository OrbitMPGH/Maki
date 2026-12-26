import { act, useState, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { UNSAFE_createBrowserHistory, unstable_HistoryRouter as HistoryRouter } from 'react-router-dom'
import { afterAll, afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { page } from 'vitest/browser'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingsRowsDrill, SettingsRowsDrillPage } from '../../components/settings/SettingsRowsDrill'
import { SettingsRows, SettingsRowsBlock } from '../../components/settings/SettingsRow'
import { UnsavedSettingsContext } from '../../components/settings/SaveButton'
import { SettingsShownContext, type SettingsPlaceKind } from '../../components/settings/settingsPlace'
import { announceSettingsTarget, forgetSettingsTarget, settingAnchor, showSettingsSection } from '../../components/settings/settingsTarget'
import { useDrillPages } from '../../components/ui/DrillPanel'
import { Modal } from '../../components/ui/Modal'
import { i18n } from '../../i18n'
import { mindModalEntries } from '../../lib/useModalHistory'
import { DownloadQueueSection, FlareSolverrCard, MadokamiCard, ReadFileCleanupSection } from './DownloadCards'
import { SettingsGroup, SettingsPlace } from './SettingsGroup'
import { SettingsSection } from './SettingsSection'
import { downloadRecord, settingsServer } from './testServer'

const startedAt = window.location.href
const history = UNSAFE_createBrowserHistory({ v5Compat: true })
mindModalEntries(history)

let host: HTMLElement
let root: Root
let server: ReturnType<typeof settingsServer>
const unsaved = new Set<string>()
const report = (id: string, dirty: boolean) => void (dirty ? unsaved.add(id) : unsaved.delete(id))

const settle = (ms = 80) => act(async () => new Promise((resolve) => setTimeout(resolve, ms)))
async function show(node: ReactNode) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () =>
    root.render(
      <MantineProvider env="test">
        <I18nProvider i18n={i18n}>
          <QueryClientProvider client={client}>
            <HistoryRouter history={history}>
              <UnsavedSettingsContext value={report}>{node}</UnsavedSettingsContext>
            </HistoryRouter>
          </QueryClientProvider>
        </I18nProvider>
      </MantineProvider>,
    ),
  )
  await settle()
}

beforeEach(async () => {
  await page.viewport(1280, 800)
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  server = settingsServer({
    '/settings/download': downloadRecord,
    '/settings/flaresolverr': { url: 'http://flare:8191' },
    '/settings/madokami': { username: 'reader', password: 'kept' },
    '/settings/readcleanup': { enabled: false, days: 9, keepLast: true },
  })
  unsaved.clear()
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
  history.push('/before')
  history.push('/settings?tab=downloads')
})
afterEach(async () => {
  forgetSettingsTarget()
  await act(async () => root.unmount())
  await settle()
  host.remove()
  vi.unstubAllGlobals()
})
afterAll(() => window.history.replaceState(null, '', startedAt))

const inSight = (el: Element) => el.closest('[hidden], [inert]') === null && el.getClientRects().length > 0
const all = (selector: string) => [...host.querySelectorAll<HTMLElement>(selector)]
const row = (name: string) => {
  const found = all('.setting-row').find((r) => r.querySelector('.setting-row-label')?.textContent?.startsWith(name))
  if (!found) throw new Error(`No row "${name}"`)
  return found
}
const opener = (name: string) => row(name).querySelector<HTMLElement>('.setting-row-open')!
const button = (name: string) => {
  const found = all('button').find((b) => b.textContent === name && inSight(b))
  if (!found) throw new Error(`No button "${name}"`)
  return found
}
const field = (label: string) => {
  const of = [...host.querySelectorAll('label')].filter((l) => l.textContent?.startsWith(label) && inSight(l))
  const found = of.map((l) => document.getElementById(l.htmlFor)).find((el) => el instanceof HTMLInputElement)
  if (!found) throw new Error(`No field "${label}"`)
  return found as HTMLInputElement
}
const press = async (el: Element) => {
  await act(async () => (el as HTMLElement).click())
  await settle()
}
const goBack = async () => {
  await act(async () => window.history.back())
  await settle()
}
const key = async (el: Element, name: string) => {
  await act(async () => el.dispatchEvent(new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true })))
  await settle()
}
async function type(el: HTMLInputElement, value: string) {
  await act(async () => {
    el.focus()
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(el, value)
    el.dispatchEvent(new Event('input', { bubbles: true }))
  })
  await settle(20)
}
const target = async (id: string) => {
  await act(async () => announceSettingsTarget(id))
  await settle()
}
const isOpenPage = () => all('.settings-group-page').some(inSight)

const place = (entry: string, as: SettingsPlaceKind, card: ReactNode) =>
  as === 'card' ? (
    card
  ) : (
    <SettingsPlace entry={entry} as={as}>
      {card}
    </SettingsPlace>
  )

/** What the card sends today, as `card`. */
async function urlSentByTheCard() {
  await show(<FlareSolverrCard />)
  await type(field('URL'), 'http://other:8191')
  await press(button('Save'))
  const request = server.sent.splice(0)
  expect(request).toHaveLength(1)
  await act(async () => root.render(null))
  server = settingsServer({ '/settings/flaresolverr': { url: 'http://flare:8191' } })
  return request
}

describe('what is typed on a page or in a fold', () => {
  it.each(['page', 'fold'] as const)('survives going back and is saved as by the card: %s', async (as) => {
    const today = await urlSentByTheCard()
    await show(
      <SettingsGroup section="connections">{place('flaresolverr', as, <FlareSolverrCard />)}</SettingsGroup>,
    )
    expect(server.sent).toEqual([])

    await press(opener('FlareSolverr'))
    await type(field('URL'), 'http://other:8191')
    await press(as === 'page' ? button('BackFlareSolverr') : opener('FlareSolverr'))
    expect(row('FlareSolverr').textContent).toContain('Not saved')
    expect(all('input').some(inSight)).toBe(false)
    expect(unsaved.size).toBe(1)

    await press(opener('FlareSolverr'))
    expect(field('URL').value).toBe('http://other:8191')
    await press(button('Save'))
    expect(server.sent).toEqual(today)
    expect(unsaved.size).toBe(0)
    if (as === 'page') await goBack()
    expect(row('FlareSolverr').textContent).not.toContain('Not saved')
  })

  it('counts every card with typed text, whichever is in sight', async () => {
    await show(
      <SettingsGroup section="connections">
        <SettingsPlace entry="flaresolverr" as="page">
          <FlareSolverrCard />
        </SettingsPlace>
        <SettingsPlace entry="madokami" as="fold">
          <MadokamiCard />
        </SettingsPlace>
      </SettingsGroup>,
    )
    await press(opener('FlareSolverr'))
    await type(field('URL'), 'http://other:8191')
    await goBack()
    await press(opener('Madokami'))
    await type(field('Username'), 'someone')
    await press(opener('Madokami'))
    expect(unsaved.size).toBe(2)
    await press(opener('FlareSolverr'))
    expect(unsaved.size).toBe(2)
  })

  it('is kept by a page of a drill whose card stands as rows, and saved from its head', async () => {
    await show(
      <SettingsGroup section="queue">
        <SettingsPlace entry="downloads" as="rows">
          <DownloadQueueSection />
        </SettingsPlace>
      </SettingsGroup>,
    )
    await press(opener('What is queued by itself'))
    await type(field('Auto-queue limit'), '14')
    await goBack()
    expect(isOpenPage()).toBe(false)
    expect(unsaved.size).toBe(1)
    expect(row('What is queued by itself').textContent).toContain('Up to 9 new chapters')
    await press(opener('What is queued by itself'))
    expect(field('Auto-queue limit').value).toBe('14')
    await press(button('Save'))
    expect(server.sent).toEqual([{ path: '/settings/download', body: { ...downloadRecord, bulkHoldThreshold: 14 } }])
  })
})

/** A drill whose pages hold two settings of the registry, one on the first page and one on another. */
function QueueLike() {
  const pages = useDrillPages<'main' | 'smart'>('main', { main: 'main', smart: 'main' })
  return (
    <SettingsSection id="downloads" title="Download queue" panelProps={{ p: 0 }}>
      <SettingsRowsDrill
        page={pages.page}
        depth={pages.depth}
        targets={['stray-chapters']}
        onTarget={pages.reset}
        targetPages={{ 'smart-download': 'smart' }}
        onTargetPage={pages.open}
      >
        {pages.page === 'main' ? (
          <SettingsRows>
            <SettingRow settingId="stray-chapters" label="Stray chapter limit" value="33" />
            <SettingRow ref={pages.rowRef('smart')} label="Smart download" value="12" onOpen={() => pages.open('smart')} />
          </SettingsRows>
        ) : (
          <SettingsRowsDrillPage title="Smart download" backRef={pages.backRef} onBack={pages.back} settingId="smart-download">
            <SettingsRowsBlock>Two fields</SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
      </SettingsRowsDrill>
    </SettingsSection>
  )
}

describe('a link to a setting', () => {
  it.each(['rows', 'page', 'fold'] as const)('lands on something in sight: %s', async (as) => {
    await show(
      <SettingsGroup section="queue">
        <SettingsPlace entry="downloads" as={as}>
          <QueueLike />
        </SettingsPlace>
        <SettingsPlace entry="read-cleanup" as="page">
          <ReadFileCleanupSection />
        </SettingsPlace>
      </SettingsGroup>,
    )
    for (const [id, within, says] of [
      ['downloads', undefined, 'Stray chapter limit'],
      ['stray-chapters', 'downloads', 'Stray chapter limit'],
      ['smart-download', 'downloads', 'Two fields'],
      ['stray-chapters', 'downloads', 'Stray chapter limit'],
      ['read-cleanup', undefined, 'Days after reading'],
      ['smart-download', 'downloads', 'Two fields'],
    ] as const) {
      await target(id)
      const anchor = settingAnchor(id, within)!
      expect(anchor, id).not.toBeNull()
      expect(inSight(anchor), id).toBe(true)
      const around = anchor.closest('.settings-group')!
      expect([...around.querySelectorAll('.setting-row-label, .settings-rows-block')].filter(inSight).map((el) => el.textContent), id).toContain(says)
      expect(all(`[id="setting-${id}"]`).filter(inSight), id).toHaveLength(1)
    }
  })

  it('opens its card when that is drawn later', async () => {
    await show(<SettingsGroup section="connections">{null}</SettingsGroup>)
    const late = vi.fn()
    await act(async () => announceSettingsTarget('flaresolverr', late))
    await show(<SettingsGroup section="connections">{place('flaresolverr', 'page', <FlareSolverrCard />)}</SettingsGroup>)
    expect(late).toHaveBeenCalled()
    expect(inSight(field('URL'))).toBe(true)
  })

  it('leaves the card alone once the reader did something else', async () => {
    await show(<SettingsGroup section="connections">{null}</SettingsGroup>)
    await act(async () => announceSettingsTarget('flaresolverr'))
    window.dispatchEvent(new PointerEvent('pointerdown'))
    await show(<SettingsGroup section="connections">{place('flaresolverr', 'page', <FlareSolverrCard />)}</SettingsGroup>)
    expect(isOpenPage()).toBe(false)
  })
})

describe('the way back', () => {
  const Queue = () => (
    <SettingsGroup section="queue">
      <SettingsPlace entry="downloads" as="rows">
        <DownloadQueueSection />
      </SettingsPlace>
    </SettingsGroup>
  )
  const Connections = () => (
    <SettingsGroup section="connections">
      <SettingsPlace entry="flaresolverr" as="page">
        <FlareSolverrCard />
      </SettingsPlace>
    </SettingsGroup>
  )

  it('is one Back from a page of a drill in a rows place, with the focus on its row', async () => {
    await show(<Queue />)
    await press(opener('Smart download'))
    expect(isOpenPage()).toBe(true)
    expect(all('.setting-row-open').some(inSight)).toBe(false)
    expect(document.activeElement).toBe(button('BackSmart download'))
    await goBack()
    expect(isOpenPage()).toBe(false)
    expect(document.activeElement).toBe(opener('Smart download'))
    expect(window.location.search).toBe('?tab=downloads')
  })

  it('goes through a drill on a page before it closes the page', async () => {
    await show(
      <SettingsGroup section="queue">
        <SettingsPlace entry="downloads" as="page">
          <DownloadQueueSection />
        </SettingsPlace>
      </SettingsGroup>,
    )
    await press(opener('Download queue'))
    await press(opener('Smart download'))
    expect(inSight(field('Chapters to fetch each time'))).toBe(true)
    await goBack()
    expect(inSight(row('Smart download'))).toBe(true)
    await goBack()
    expect(isOpenPage()).toBe(false)
    expect(document.activeElement).toBe(opener('Download queue'))
    await goBack()
    expect(window.location.pathname).toBe('/before')
  })

  it('closes the page opened last of two groups', async () => {
    await show(
      <>
        <Queue />
        <Connections />
      </>,
    )
    await press(opener('Smart download'))
    await press(opener('FlareSolverr'))
    await goBack()
    expect(inSight(opener('FlareSolverr'))).toBe(true)
    expect(inSight(field('Chapters to fetch each time'))).toBe(true)
    await key(document.body, 'Escape')
    expect(isOpenPage()).toBe(false)
    await goBack()
    expect(window.location.pathname).toBe('/before')
  })

  it('by its own button hands the focus to the row and takes the history entry with it', async () => {
    await show(<Connections />)
    await press(opener('FlareSolverr'))
    const back = button('BackFlareSolverr')
    expect(document.activeElement).toBe(back)
    await press(back)
    expect(document.activeElement).toBe(opener('FlareSolverr'))
    expect((window.history.state as { modal?: string } | null)?.modal).toBeUndefined()
    await goBack()
    expect(window.location.pathname).toBe('/before')
  })

  it('by Escape waits for a field and for a window', async () => {
    function WithWindow() {
      const [opened, setOpened] = useState(false)
      return (
        <SettingsSection id="flaresolverr" title="FlareSolverr">
          <input data-testid="name" type="text" />
          <button type="button" onClick={() => setOpened(true)}>
            Rules
          </button>
          <Modal opened={opened} onClose={() => setOpened(false)} title="Rules of it">
            Inside
          </Modal>
        </SettingsSection>
      )
    }
    await show(<SettingsGroup section="connections">{place('flaresolverr', 'page', <WithWindow />)}</SettingsGroup>)
    await press(opener('FlareSolverr'))
    await key(host.querySelector('[data-testid="name"]')!, 'Escape')
    expect(isOpenPage()).toBe(true)
    await press(button('Rules'))
    expect(document.body.textContent).toContain('Inside')
    await key(document.activeElement ?? document.body, 'Escape')
    expect(document.body.textContent).not.toContain('Inside')
    expect(isOpenPage()).toBe(true)
    await key(document.body, 'Escape')
    expect(isOpenPage()).toBe(false)
  })

  it('leaves no dead entry when the tab is left with a page open', async () => {
    await show(<Connections />)
    await press(opener('FlareSolverr'))
    await act(async () => history.push('/settings?tab=library'))
    await show(null)
    await goBack()
    expect(window.location.search).toBe('?tab=downloads')
    await goBack()
    expect(window.location.pathname).toBe('/before')
  })

  it('is asked for by a link to the section', async () => {
    await show(<Queue />)
    await press(opener('Smart download'))
    await act(async () => showSettingsSection('queue'))
    await settle()
    expect(isOpenPage()).toBe(false)
  })
})

it.each(['card', 'rows', 'page', 'fold'] as const)('saves a switch with the same request: %s', async (as) => {
  await show(
    as === 'card' ? (
      <DownloadQueueSection />
    ) : (
      <SettingsGroup section="queue">{place('downloads', as, <DownloadQueueSection />)}</SettingsGroup>
    ),
  )
  if (as === 'page' || as === 'fold') await press(opener('Download queue'))
  await press(opener('What is queued by itself'))
  expect(server.sent).toEqual([])
  await press(row('Check quiet series less often').querySelector('input')!)
  expect(server.sent).toEqual([{ path: '/settings/download', body: { ...downloadRecord, adaptiveRefresh: true } }])
})

describe('what the account may not see', () => {
  it('leaves no row and no line for one entry', async () => {
    await show(
      <SettingsShownContext value={new Set(['madokami'])}>
        <SettingsGroup section="connections">
          <SettingsPlace entry="flaresolverr" as="page">
            <FlareSolverrCard />
          </SettingsPlace>
          <SettingsPlace entry="madokami" as="fold">
            <MadokamiCard />
          </SettingsPlace>
        </SettingsGroup>
      </SettingsShownContext>,
    )
    const places = all('.settings-place')
    expect(places.map((p) => p.id)).toEqual(['setting-madokami'])
    expect(getComputedStyle(places[0]).borderTopWidth).toBe('0px')
  })

  it('draws no line for a card that has nothing to show', async () => {
    const Nothing = () => null
    await show(
      <SettingsGroup section="connections">
        <SettingsPlace entry="flaresolverr" as="page">
          <Nothing />
        </SettingsPlace>
        <SettingsPlace entry="madokami" as="fold">
          <MadokamiCard />
        </SettingsPlace>
      </SettingsGroup>,
    )
    const [empty, card] = all('.settings-place')
    expect(getComputedStyle(empty).display).toBe('none')
    expect(getComputedStyle(card).borderTopWidth).toBe('0px')
  })

  it('leaves no heading for a section without entries', async () => {
    await show(
      <SettingsShownContext value={new Set(['downloads'])}>
        <SettingsGroup section="connections">{place('flaresolverr', 'page', <FlareSolverrCard />)}</SettingsGroup>
      </SettingsShownContext>,
    )
    expect(host.querySelector('section, h2')).toBeNull()
  })
})
