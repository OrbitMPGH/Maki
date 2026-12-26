import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { AfterSignIn } from '../../../../.storybook/AfterSignIn'
import { api, failWith, neverResolve } from '../../../../.storybook/mocks/api'
import { settingsMsw } from '../../../../.storybook/mocks/settings'
import { connectionTests, customSourceInfos, downloadSettings, sources } from '../../../../.storybook/mocks/settings/data'
import { recordServer } from '../../../../.storybook/mocks/record'
import { onPhone } from '../../../../.storybook/phone'
import type { ConnectionTestStatus } from '../../../api/hooks'
import SettingsPage from '../../SettingsPage'
import { NewSettingsContext } from '../newSettings'
import { SETTINGS_ENTRIES } from '../registry'
import { Layout } from './DownloadsTabLayout'

const at = (address: string) => ({ router: { path: '/settings', initialEntries: [address] } })

const meta = {
  title: 'pages/settings/tabs/DownloadsTab',
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at('/settings?tab=downloads'), msw: settingsMsw() },
  render: () => (
    <AfterSignIn>
      <SettingsPage />
    </AfterSignIn>
  ),
} satisfies Meta

export default meta
type Story = StoryObj<typeof meta>
type Canvas = ReturnType<typeof within>

/** A row of a section. The list of cards beside them has buttons with the same names. */
const rowOf = (canvas: Canvas, name: RegExp) =>
  waitFor(() => {
    const row = canvas.queryAllByRole('button', { name }).find((button: HTMLElement) => button.closest('.settings-group'))
    if (!row || row.matches(':disabled')) throw new Error(`No row ${name}`)
    return row
  })
/** What stands out past the right edge of the screen. */
const tooWide = (canvasElement: HTMLElement) =>
  [...canvasElement.querySelectorAll('.settings-group *')]
    .filter((el) => el.getBoundingClientRect().right > window.innerWidth)
    .map((el) => el.className)
const SERVICES = ['FlareSolverr', 'Indexer', 'Download client', 'Madokami', 'Source proxy']
/** The services in the order they stand. */
const services = (canvasElement: HTMLElement) =>
  [...canvasElement.querySelectorAll('#section-connections .setting-row-open')]
    .map((row) => SERVICES.find((name) => row.textContent?.startsWith(name)))
    .filter((name) => name !== undefined)

const passed = (key: ConnectionTestStatus['key']): ConnectionTestStatus => ({
  key,
  ok: true,
  message: null,
  testedAt: new Date(Date.now() - 12 * 60_000).toISOString(),
})
const allPassed: ConnectionTestStatus[] = [
  passed('flaresolverr'),
  passed('indexer:prowlarr'),
  passed('downloadclient'),
  passed('madokami'),
  passed('sourceproxy'),
]
const testsAnswer = (tests: ConnectionTestStatus[]) =>
  http.get(api('/settings/connection-tests'), () => HttpResponse.json(tests))

export const AllSetUp: Story = {
  parameters: { msw: settingsMsw(testsAnswer(allPassed)) },
  play: async ({ canvas, canvasElement }) => {
    for (const name of ['Sources', 'Connections', 'Queue', 'Quality and upgrades']) {
      await expect(await canvas.findByRole('heading', { name })).toBeVisible()
    }
    await rowOf(canvas, /^FlareSolverr.*Connected/)
    await expect(services(canvasElement)).toEqual(SERVICES)
    await rowOf(canvas, /^Languages English/)
    await rowOf(canvas, /^Volume releases/)
    // No address, key or name of an account on a closed row.
    const shown = canvasElement.querySelector<HTMLElement>('#section-connections')!.innerText
    await expect(shown).not.toMatch(/192\.168|:\/\/|reader/)
  },
}

export const NothingSetUp: Story = {
  parameters: {
    msw: settingsMsw(
      testsAnswer([]),
      http.get(api('/settings/flaresolverr'), () => HttpResponse.json({ url: null })),
      http.get(api('/settings/indexer'), () => HttpResponse.json({ backend: 'prowlarr', url: null, apiKey: null })),
      http.get(api('/settings/downloadclient'), () =>
        HttpResponse.json({ kind: null, url: null, username: null, password: null, label: null, pathMapFrom: null, pathMapTo: null }),
      ),
      http.get(api('/settings/madokami'), () => HttpResponse.json({ username: null, password: null })),
      http.get(api('/settings/source-proxy'), () => HttpResponse.json({ url: null, sources: [] })),
      http.get(api('/search/sources'), () =>
        HttpResponse.json(sources.map((s) => ({ ...s, needsFlareSolverr: false, seriesCount: 0 }))),
      ),
      http.get(api('/upgrade-profiles'), () => HttpResponse.json([])),
      http.get(api('/quality-formats'), () => HttpResponse.json([])),
    ),
  },
  play: async ({ canvas, canvasElement }) => {
    await rowOf(canvas, /^FlareSolverr.*Not needed/)
    await rowOf(canvas, /^Madokami.*Not needed/)
    await rowOf(canvas, /^Indexer.*Not set up/)
    await expect(services(canvasElement)).toEqual(SERVICES)
    await expect(canvas.getByRole('button', { name: 'Test all' })).toBeDisabled()
    await rowOf(canvas, /^Volume releases.*Needs an indexer/)
    await expect(canvas.getByText('No quality profiles yet')).toBeVisible()
  },
}

/** Set-up services first, in their usual order. */
export const SetUpFirst: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/flaresolverr'), () => HttpResponse.json({ url: null })),
      http.get(api('/settings/madokami'), () => HttpResponse.json({ username: null, password: null })),
    ),
  },
  play: async ({ canvas, canvasElement }) => {
    await rowOf(canvas, /^Indexer/)
    await expect(services(canvasElement)).toEqual(['Indexer', 'Download client', 'Source proxy', 'FlareSolverr', 'Madokami'])
  },
}

/** One service and one source don't answer. */
export const OneFailing: Story = {
  parameters: {
    msw: settingsMsw(
      testsAnswer(connectionTests),
      http.get(api('/search/sources'), () =>
        HttpResponse.json(sources.map((s) => (s.name === 'comick' ? { ...s, notAnswering: true } : s))),
      ),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^FlareSolverr.*Failing/))
    await expect(await canvas.findByText('FlareSolverr did not answer. Check the URL and that it is running.')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /Comick\s*Not answering/ })).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/flaresolverr'), neverResolve),
      http.get(api('/search/sources'), neverResolve),
      http.get(api('/settings/download'), neverResolve),
    ),
  },
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('heading', { name: 'Connections' })
    await waitFor(() => expect(canvasElement.querySelectorAll('.service-wait-row')).toHaveLength(5))
    await expect(canvas.getByRole('button', { name: 'Speed and retries' })).toBeDisabled()
  },
}

const flareRecord = recordServer('/settings/flaresolverr', { url: 'http://192.168.1.10:8191' })

/** Typed, closed and opened again: it is still there, and Save sends it. */
export const TypedInAClosedService: Story = {
  parameters: { msw: settingsMsw(...flareRecord.handlers) },
  beforeEach: flareRecord.reset,
  play: async ({ canvas, userEvent }) => {
    const flare = await rowOf(canvas, /^FlareSolverr/)
    await userEvent.click(flare)
    const url = await canvas.findByRole('textbox', { name: 'URL' })
    await waitFor(() => expect(url).toHaveValue('http://192.168.1.10:8191'))
    await userEvent.type(url, '/v2')
    await userEvent.click(flare)
    await rowOf(canvas, /^FlareSolverr.*Not saved/)
    await userEvent.click(flare)
    await expect(await canvas.findByRole('textbox', { name: 'URL' })).toHaveValue('http://192.168.1.10:8191/v2')
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(flareRecord.sent).toEqual([{ url: 'http://192.168.1.10:8191/v2' }]))
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
  },
}

const asked: { path: string; body: unknown }[] = []
const testOf = (path: string, answer: () => Response) =>
  http.post(api(path), async ({ request }) => {
    asked.push({ path, body: await request.json() })
    return answer()
  })
const fine = () => HttpResponse.json({ success: true })

/** Every service as it is saved, one after the other. One with something typed is left out. */
export const TestAll: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/connection-tests'), () =>
        HttpResponse.json(
          asked.some((test) => test.path.includes('indexer'))
            ? [{ ...passed('indexer:prowlarr'), ok: false, message: 'Prowlarr refused the API key.' }, passed('downloadclient')]
            : [],
        ),
      ),
      testOf('/settings/flaresolverr/test', fine),
      testOf('/settings/indexer/test', () => failWith(502, 'Prowlarr refused the API key.')),
      testOf('/settings/downloadclient/test', fine),
      testOf('/settings/madokami/test', fine),
      testOf('/settings/source-proxy/test', () =>
        HttpResponse.json({ success: true, status: 200, allowsPrivate: false, flareSolverr: true }),
      ),
    ),
  },
  beforeEach: () => {
    asked.length = 0
  },
  play: async ({ canvas, userEvent }) => {
    const flare = await rowOf(canvas, /^FlareSolverr/)
    await userEvent.click(flare)
    await userEvent.type(await canvas.findByRole('textbox', { name: 'URL' }), '/v2')
    await userEvent.click(flare)
    await userEvent.click(canvas.getByRole('button', { name: 'Test all' }))
    await waitFor(() => expect(asked).toHaveLength(4))
    // Nothing but what names the test: the server takes the saved address and keys.
    await expect(asked).toEqual([
      { path: '/settings/indexer/test', body: { backend: 'prowlarr' } },
      { path: '/settings/downloadclient/test', body: {} },
      { path: '/settings/madokami/test', body: {} },
      { path: '/settings/source-proxy/test', body: { source: 'weebcentral' } },
    ])
    const body = within(document.body)
    await expect(await body.findByText('Tests done. Connected: 3. Failing: 1.')).toBeInTheDocument()
    await expect(await body.findByText('Not tested because of unsaved changes: FlareSolverr')).toBeVisible()
    await rowOf(canvas, /^Indexer.*Failing/)
    await rowOf(canvas, /^FlareSolverr.*Not saved/)
  },
}

/** The proxy is not tried without a source to try it on, which is said and not only seen in its row. */
export const TestAllLeavesOut: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/source-proxy'), () => HttpResponse.json({ url: 'http://proxy:3128', sources: [] })),
      testOf('/settings/flaresolverr/test', fine),
      testOf('/settings/indexer/test', fine),
      testOf('/settings/downloadclient/test', fine),
      testOf('/settings/madokami/test', fine),
    ),
  },
  beforeEach: () => {
    asked.length = 0
  },
  play: async ({ canvas, userEvent }) => {
    await rowOf(canvas, /^Source proxy/)
    await userEvent.click(canvas.getByRole('button', { name: 'Test all' }))
    const body = within(document.body)
    await expect(await body.findByText('Not tested because something is missing: Source proxy')).toBeVisible()
    await expect(await body.findByText('Tests done. Connected: 4. Failing: 0.')).toBeInTheDocument()
    await expect(asked).toHaveLength(4)
  },
}

export const TestAllWarnsAboutTheProxy: Story = {
  parameters: {
    msw: settingsMsw(
      testOf('/settings/flaresolverr/test', fine),
      testOf('/settings/indexer/test', fine),
      testOf('/settings/downloadclient/test', fine),
      testOf('/settings/madokami/test', fine),
      testOf('/settings/source-proxy/test', () =>
        HttpResponse.json({ success: true, status: 200, allowsPrivate: true, flareSolverr: null }),
      ),
    ),
  },
  beforeEach: () => {
    asked.length = 0
  },
  play: async ({ canvas, userEvent }) => {
    await rowOf(canvas, /^Source proxy/)
    await userEvent.click(canvas.getByRole('button', { name: 'Test all' }))
    await expect(await within(document.body).findByText(/it also connects to private addresses/)).toBeVisible()
  },
}

const linkTo = (query: string): Pick<Story, 'parameters'> => ({ parameters: at(`/settings?tab=downloads&${query}`) })

export const LinkToAService: Story = {
  ...linkTo('s=downloadclient'),
  play: async ({ canvas }) => {
    const row = await rowOf(canvas, /^Download client/)
    await waitFor(() => expect(row).toHaveAttribute('aria-expanded', 'true'))
    await expect(await canvas.findByRole('textbox', { name: 'Label' })).toBeVisible()
  },
}

export const LinkToAnInnerPage: Story = {
  ...linkTo('s=volume-first'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('switch', { name: 'Look for volume releases first' })).toBeInTheDocument()
    await expect(canvas.getByRole('button', { name: 'Back Whole volumes' })).toBeVisible()
  },
}

export const LinkToManageSources: Story = {
  ...linkTo('s=sources&sources=manage'),
  play: async ({ canvasElement }) => {
    const dialog = within(await within(canvasElement.ownerDocument.body).findByRole('dialog'))
    await expect(await dialog.findByRole('switch', { name: 'Enable MangaDex' })).toBeInTheDocument()
  },
}

export const LinkToEditASource: Story = {
  parameters: {
    ...at('/settings?tab=downloads&s=sources&sources=edit:custom-quietpen'),
    msw: settingsMsw(http.get(api('/search/sources'), () => HttpResponse.json([...sources, ...customSourceInfos]))),
  },
  play: async ({ canvasElement }) => {
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(() => expect(body.getAllByRole('dialog')).toHaveLength(2))
    await expect(await body.findByText('Edit custom source')).toBeInTheDocument()
  },
}

let refusal = ''
/** Each number the server can refuse, saved from the rows: its page opens with the reason on its field. */
export const RefusedNumbersOpenTheirPage: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/download'), () => HttpResponse.json(downloadSettings)),
      http.put(api('/settings/download'), () => failWith(400, `Refused: ${refusal}`, refusal)),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    for (const [code, row, label] of [
      ['error.settings.downloadTimeoutRange', /^Speed and retries/, 'Time limit per chapter'],
      ['error.settings.bulkHoldRange', /^What is queued by itself/, 'Auto-queue limit'],
      ['error.settings.strayChapterRange', /^What is queued by itself/, 'Stray chapter limit'],
      ['error.settings.smartChaptersLeftRange', /^Smart download/, 'Fetch more when unread chapters drop to'],
      ['error.settings.smartChaptersRange', /^Smart download/, 'Chapters to fetch each time'],
    ] as const) {
      refusal = code
      await userEvent.click(await rowOf(canvas, row))
      const field = await canvas.findByRole('textbox', { name: label })
      await userEvent.clear(field)
      await userEvent.type(field, '9')
      await userEvent.click(canvas.getByRole('button', { name: /^Back/ }))
      await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
      await waitFor(() => expect(canvas.getByRole('textbox', { name: label })).toHaveAttribute('aria-invalid', 'true'))
      await expect(canvas.getByText(`Refused: ${code}`)).toBeVisible()
      await userEvent.click(canvas.getByRole('button', { name: 'Discard' }))
      await userEvent.click(canvas.getByRole('button', { name: /^Back/ }))
    }
  },
}

/** One new control in each card that has pages. */
export const NewInside: Story = {
  parameters: at('/settings'),
  render: () => (
    <div style={{ display: 'grid', gap: 32, maxWidth: 1000, padding: 24 }}>
      <NewSettingsContext
        value={new Set(['volume-first', 'languages', 'stray-chapters', 'stalled-torrents', 'minimum-seeders', 'upgrade-unread-only', 'formats'])}
      >
        <Layout shown={new Set(SETTINGS_ENTRIES.map((entry) => entry.id))} />
      </NewSettingsContext>
    </div>
  ),
  play: async ({ canvas }) => {
    for (const name of [
      /^Whole volumes New/,
      /^Languages New/,
      /^What is queued by itself New/,
      /^Download client New/,
      /^Volume releases New/,
      /^Quality formats New/,
    ]) {
      await expect(await rowOf(canvas, name)).toBeVisible()
    }
  },
}

export const Phone: Story = {
  ...onPhone(),
  parameters: { ...onPhone().parameters, msw: settingsMsw(testsAnswer(allPassed)) },
  play: async ({ canvas, canvasElement }) => {
    await rowOf(canvas, /^FlareSolverr.*Connected/)
    await expect(tooWide(canvasElement)).toEqual([])
  },
}

/** Everything here is for an admin, so a member has no such tab. */
export const Member: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await canvas.findByRole('tab', { name: 'Account' })
    await expect(canvas.queryByRole('tab', { name: 'Downloads' })).toBeNull()
    await expect(canvas.queryByRole('heading', { name: 'Connections' })).toBeNull()
  },
}
