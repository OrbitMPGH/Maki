import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith } from '../../../.storybook/mocks/api'
import {
  downloadSettings,
  indexerJackett,
  indexerProwlarr,
  readFileCleanup,
  sourceLanguages,
  sourcePriority,
  sources,
  upgradeSettings,
} from '../../../.storybook/mocks/settings/data'
import {
  DownloadClientCard,
  DownloadQueueSection,
  FlareSolverrCard,
  MadokamiCard,
  IndexerSection,
  ReadFileCleanupSection,
  SourceLanguageSection,
  SourcePrioritySection,
  SourceProxyCard,
  UpgradeScanSection,
  VolumeReleasesSection,
} from './DownloadCards'

const meta = {
  component: DownloadQueueSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 860 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof DownloadQueueSection>

export default meta
type Story = StoryObj<typeof meta>

type Canvas = ReturnType<typeof within>
type User = { click: (element: Element) => Promise<void> }

// A drill row opens its page in the card; the page's back header shows once it is there.
async function openRow(canvas: Canvas, userEvent: User, row: RegExp) {
  const button = await canvas.findByRole('button', { name: row })
  await waitFor(() => expect(button).toBeEnabled())
  await userEvent.click(button)
  await canvas.findByRole('button', { name: /^Back/ })
}

export const DownloadQueueEditShowsSave: Story = {
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Chapters at once.*2/ })).toBeVisible())
    await openRow(canvas, userEvent, /^Chapters at once/)
    const field = await canvas.findByRole('textbox', { name: 'Concurrent chapter downloads' })
    await waitFor(() => expect(field).toHaveValue('2'))
    await userEvent.clear(field)
    await userEvent.type(field, '4')
    await expect(await canvas.findByText('Unsaved')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Discard' }))
    await waitFor(() => expect(field).toHaveValue('2'))
    await expect(canvas.queryByText('Unsaved')).toBeNull()
  },
}

const onDownloadSave = fn()

export const DownloadQueueSave: Story = {
  parameters: {
    msw: settingsMsw(
      http.put(api('/settings/download'), async ({ request }) => {
        const body = await request.json()
        onDownloadSave(body)
        return HttpResponse.json(body)
      }),
    ),
  },
  beforeEach: () => onDownloadSave.mockClear(),
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Chapters at once.*2/ })).toBeVisible())
    await openRow(canvas, userEvent, /^Chapters at once/)
    const field = await canvas.findByRole('textbox', { name: 'Concurrent chapter downloads' })
    await waitFor(() => expect(field).toHaveValue('2'))
    await userEvent.clear(field)
    await userEvent.type(field, '3')
    await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
    await expect(await within(document.body).findByText('Saved')).toBeVisible()
    // The edited field goes out and every other setting rides along unchanged.
    await waitFor(() => expect(onDownloadSave).toHaveBeenCalledWith({ ...downloadSettings, concurrentChapters: 3 }))
  },
}

export const DownloadQueueSaveRejected: Story = {
  parameters: { msw: settingsMsw(http.put(api('/settings/download'), () => failWith(400, 'Concurrent downloads must be between 1 and 8.'))) },
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Chapters at once.*2/ })).toBeVisible())
    await openRow(canvas, userEvent, /^Chapters at once/)
    const field = await canvas.findByRole('textbox', { name: 'Concurrent chapter downloads' })
    await waitFor(() => expect(field).toHaveValue('2'))
    await userEvent.clear(field)
    await userEvent.type(field, '3')
    await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
    // The edit stays unsaved when the server refuses it.
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Save' })).toBeEnabled())
    await expect(await canvas.findByText('Unsaved')).toBeVisible()
    await expect(within(document.body).queryByText('Saved')).toBeNull()
  },
}

export const DownloadQueueRangeErrorOnField: Story = {
  parameters: {
    msw: settingsMsw(
      http.put(api('/settings/download'), () =>
        failWith(400, 'Concurrent downloads must be between 1 and 8.', 'error.settings.concurrentDownloadsRange'),
      ),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Chapters at once.*2/ })).toBeVisible())
    await openRow(canvas, userEvent, /^Chapters at once/)
    const field = await canvas.findByRole('textbox', { name: 'Concurrent chapter downloads' })
    await waitFor(() => expect(field).toHaveValue('2'))
    await userEvent.clear(field)
    await userEvent.type(field, '3')
    // Saved from the first page, the refusal opens the field's page and shows under the field.
    await userEvent.click(canvas.getByRole('button', { name: /^Back/ }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
    const refused = await canvas.findByRole('textbox', { name: 'Concurrent chapter downloads' })
    await waitFor(() => expect(refused).toHaveAttribute('aria-invalid', 'true'))
    await expect(canvas.getByText('Concurrent downloads must be between 1 and 8.')).toBeVisible()
    // Shown on the field only: no toast repeats it.
    await new Promise((resolve) => setTimeout(resolve, 400))
    await expect(within(document.body).getAllByText('Concurrent downloads must be between 1 and 8.')).toHaveLength(1)
    // Discard puts the saved value back and clears the error, which stays gone when the same value is typed again.
    await userEvent.click(canvas.getByRole('button', { name: 'Discard' }))
    await waitFor(() => expect(refused).not.toHaveAttribute('aria-invalid', 'true'))
    await userEvent.clear(refused)
    await userEvent.type(refused, '3')
    await expect(refused).not.toHaveAttribute('aria-invalid', 'true')
  },
}

export const DownloadQueueNoTimeout: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/settings/download'), () => HttpResponse.json({ ...downloadSettings, itemTimeoutMinutes: 0, bulkHoldThreshold: 0, strayChapterLimit: 0 }))),
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Time limit per chapter.*No limit/ })).toBeVisible())
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Auto-queue limit.*Always queue/ })).toBeVisible())
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Stray chapter limit.*Keep every chapter/ })).toBeVisible())
  },
}

export const StrayChapterLimit: Story = {
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Stray chapter limit.*Jumps over 20/ })).toBeVisible())
    await openRow(canvas, userEvent, /^Stray chapter limit/)
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Stray chapter limit' })).toHaveValue('20'))
  },
}

export const SmartDownload: Story = {
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Smart download.*Fetch 10/ })).toBeVisible())
    await openRow(canvas, userEvent, /^Smart download/)
    const left = await canvas.findByRole('textbox', { name: 'Fetch more when unread chapters drop to' })
    await waitFor(() => expect(left).toHaveValue('5'))
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Chapters to fetch each time' })).toHaveValue('10'))
  },
}

export const ReadFileCleanupOff: Story = {
  render: () => <ReadFileCleanupSection />,
  play: async ({ canvas }) => {
    const toggle = await canvas.findByRole('switch', { name: /^Delete read chapters for every series/ })
    await waitFor(() => expect(toggle).not.toBeChecked())
  },
}

export const ReadFileCleanupOn: Story = {
  render: () => <ReadFileCleanupSection />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/readcleanup'), () => HttpResponse.json({ ...readFileCleanup, enabled: true, days: 14 }))),
  },
  play: async ({ canvas }) => {
    const toggle = await canvas.findByRole('switch', { name: /^Delete read chapters for every series/ })
    await waitFor(() => expect(toggle).toBeChecked())
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Days after reading.*14 days/ })).toBeVisible())
  },
}

export const LanguagesToggleMarksUnsaved: Story = {
  render: () => <SourceLanguageSection />,
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Add French' }))
    await expect(await canvas.findByText('Unsaved')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Remove French' })).toBeVisible()
  },
}

/** A saved set with every language off says so until one is added back. */
export const LanguagesNoneEnabledBlocksSave: Story = {
  render: () => <SourceLanguageSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/sources/languages'), () =>
        HttpResponse.json({ ...sourceLanguages, order: ['en', 'fr'], disabled: ['en', 'fr'] }),
      ),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('At least one language must stay enabled.')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Add French' }))
    await waitFor(() => expect(canvas.queryByText('At least one language must stay enabled.')).toBeNull())
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Save' })).toBeEnabled())
  },
}

/** Adding or removing a language keeps focus on that language's other button. */
export const LanguagesKeepFocus: Story = {
  render: () => <SourceLanguageSection />,
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Add French' }))
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Remove French' })).toHaveFocus())
    await userEvent.click(canvas.getByRole('button', { name: 'Remove French' }))
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Add French' })).toHaveFocus())
  },
}

/** The last language that is on cannot be removed, so there is always one to download in. */
export const LanguagesKeepsTheLastOne: Story = {
  render: () => <SourceLanguageSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/sources/languages'), () => HttpResponse.json({ ...sourceLanguages, order: ['en'], disabled: [] })),
    ),
  },
  play: async ({ canvas }) => {
    const remove = await canvas.findByRole('button', { name: 'Remove English' })
    await waitFor(() => expect(remove).toBeDisabled())
  },
}

export const Sources: Story = {
  render: () => <SourcePrioritySection />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/of 8 sources enabled/)).toBeVisible()
    await expect(await canvas.findByText(/Covers \d+ languages/)).toBeVisible()
  },
}

/** Madokami's digital chapters jump the order, so the choice says so once the source is on. */
export const SourcesWithMadokami: Story = {
  render: () => <SourcePrioritySection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/search/sources'), () =>
        HttpResponse.json([...sources, { ...sources[0], name: 'madokami', displayName: 'Madokami', scanlationGroups: false }]),
      ),
      http.get(api('/settings/sources/priority'), () =>
        HttpResponse.json({ ...sourcePriority, order: [...sourcePriority.order, 'madokami'] }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/^Madokami's digital chapters go first/)).toBeVisible()
  },
}

export const SourcesPickByQuality: Story = {
  render: () => <SourcePrioritySection />,
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText(/of 8 sources enabled/)
    await userEvent.click(await canvas.findByRole('radio', { name: 'Best measured quality' }))
    await expect(await canvas.findByText('Unsaved')).toBeVisible()
  },
}

export const SourcesManageOpensModal: Story = {
  render: () => <SourcePrioritySection />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Manage sources' }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await waitFor(() => expect(dialog).toBeVisible())
  },
}

export const FlareSolverr: Story = {
  render: () => <FlareSolverrCard />,
  play: async ({ canvas }) => {
    const url = await canvas.findByRole('textbox', { name: 'URL' })
    await waitFor(() => expect(url).toHaveValue('http://192.168.1.10:8191'))
  },
}

export const Madokami: Story = {
  render: () => <MadokamiCard />,
  play: async ({ canvas, userEvent }) => {
    const username = await canvas.findByRole('textbox', { name: 'Username' })
    await waitFor(() => expect(username).toHaveValue('reader'))
    await userEvent.click(await canvas.findByRole('button', { name: 'Test' }))
    await expect(await within(document.body).findByText('Madokami is reachable')).toBeVisible()
  },
}

export const FlareSolverrTest: Story = {
  render: () => <FlareSolverrCard />,
  play: async ({ canvas, userEvent }) => {
    const url = await canvas.findByRole('textbox', { name: 'URL' })
    await waitFor(() => expect(url).toHaveValue('http://192.168.1.10:8191'))
    await userEvent.click(await canvas.findByRole('button', { name: 'Test' }))
    await expect(await within(document.body).findByText('FlareSolverr is reachable')).toBeVisible()
  },
}

export const FlareSolverrUnreachable: Story = {
  render: () => <FlareSolverrCard />,
  parameters: {
    msw: settingsMsw(http.post(api('/settings/flaresolverr/test'), () => failWith(502, 'Could not connect to http://192.168.1.10:8191.'))),
  },
  play: async ({ canvas, userEvent }) => {
    const url = await canvas.findByRole('textbox', { name: 'URL' })
    await waitFor(() => expect(url).toHaveValue('http://192.168.1.10:8191'))
    await userEvent.click(await canvas.findByRole('button', { name: 'Test' }))
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Test' })).toBeEnabled())
    await expect(within(document.body).queryByText('FlareSolverr is reachable')).toBeNull()
  },
}

const savedSourceProxy = fn()

export const SourceProxyNotSetUp: Story = {
  render: () => <SourceProxyCard />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/source-proxy'), () => HttpResponse.json({ url: null, sources: [] }))),
  },
  play: async ({ canvas }) => {
    await canvas.findByRole('textbox', { name: 'URL' })
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Test' })).toBeDisabled())
  },
}

export const SourceProxyTest: Story = {
  render: () => <SourceProxyCard />,
  play: async ({ canvas, userEvent }) => {
    const url = await canvas.findByRole('textbox', { name: 'URL' })
    await waitFor(() => expect(url).toHaveValue('http://192.168.1.20:3128'))
    await userEvent.click(await canvas.findByRole('button', { name: 'Test' }))
    await expect(await within(document.body).findByText('The proxy reached Weeb Central')).toBeVisible()
  },
}

export const SourceProxyAllowsPrivate: Story = {
  render: () => <SourceProxyCard />,
  parameters: {
    msw: settingsMsw(http.post(api('/settings/source-proxy/test'), () =>
      HttpResponse.json({ success: true, status: 200, allowsPrivate: true, flareSolverr: null }))),
  },
  play: async ({ canvas, userEvent }) => {
    const url = await canvas.findByRole('textbox', { name: 'URL' })
    await waitFor(() => expect(url).toHaveValue('http://192.168.1.20:3128'))
    await userEvent.click(await canvas.findByRole('button', { name: 'Test' }))
    await expect(await within(document.body).findByText(/also connects to private addresses/)).toBeVisible()
  },
}

export const SourceProxySave: Story = {
  render: () => <SourceProxyCard />,
  parameters: {
    msw: settingsMsw(http.put(api('/settings/source-proxy'), async ({ request }) => {
      const body = await request.json()
      savedSourceProxy(body)
      return HttpResponse.json(body)
    })),
  },
  play: async ({ canvas, userEvent }) => {
    const url = await canvas.findByRole('textbox', { name: 'URL' })
    await waitFor(() => expect(url).toHaveValue('http://192.168.1.20:3128'))
    await userEvent.clear(url)
    await userEvent.type(url, 'http://10.0.0.9:8888')
    await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
    await waitFor(() => expect(savedSourceProxy).toHaveBeenCalledWith({ url: 'http://10.0.0.9:8888', sources: ['weebcentral'] }))
  },
}

export const DownloadClient: Story = {
  render: () => <DownloadClientCard />,
  play: async ({ canvas }) => {
    const client = await canvas.findByLabelText('Client')
    await waitFor(() => expect(client).toHaveValue('qBittorrent'))
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Username' })).toHaveValue('maki'))
  },
}

export const DownloadClientNotConfigured: Story = {
  render: () => <DownloadClientCard />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/downloadclient'), () =>
        HttpResponse.json({ kind: null, url: null, username: null, password: null, label: null, pathMapFrom: null, pathMapTo: null }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByLabelText('Client')).toHaveValue(''))
  },
}

export const DownloadClientDelugeHasNoUsername: Story = {
  render: () => <DownloadClientCard />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/downloadclient'), () =>
        HttpResponse.json({ kind: 'deluge', url: 'http://192.168.1.20:8112', username: null, password: null, label: null, pathMapFrom: null, pathMapTo: null }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByLabelText('Client')).toHaveValue('Deluge'))
    await expect(canvas.queryByRole('textbox', { name: 'Username' })).toBeNull()
  },
}

export const UpgradeScan: Story = {
  render: () => <UpgradeScanSection />,
  play: async ({ canvas }) => {
    const toggle = await canvas.findByRole('switch', { name: /^Run the daily scan/ })
    await waitFor(() => expect(toggle).toBeChecked())
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Default profile.*Balanced/ })).toBeVisible())
  },
}

export const UpgradeScanOff: Story = {
  render: () => <UpgradeScanSection />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/upgrades'), () => HttpResponse.json({ ...upgradeSettings, enabled: false, defaultProfileId: null }))),
  },
  play: async ({ canvas }) => {
    const toggle = await canvas.findByRole('switch', { name: /^Run the daily scan/ })
    await waitFor(() => expect(toggle).not.toBeChecked())
  },
}

export const UpgradeScanNow: Story = {
  render: () => <UpgradeScanSection />,
  play: async ({ canvas, userEvent }) => {
    const button = await canvas.findByRole('button', { name: 'Scan now' })
    await waitFor(() => expect(button).toBeEnabled())
    await userEvent.click(button)
  },
}

const onReadChaptersSave = fn()

export const UpgradeScanSkipReadChapters: Story = {
  render: () => <UpgradeScanSection />,
  parameters: {
    msw: settingsMsw(
      http.put(api('/settings/upgrades'), async ({ request }) => {
        const body = await request.json()
        onReadChaptersSave(body)
        return HttpResponse.json(body)
      }),
    ),
  },
  beforeEach: () => onReadChaptersSave.mockClear(),
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Read chapters.*Scanned/ })).toBeVisible())
    await openRow(canvas, userEvent, /^Read chapters/)
    await userEvent.click(await canvas.findByRole('radio', { name: /^Skipped/ }))
    await userEvent.click(await canvas.findByRole('button', { name: /^Back/ }))
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Read chapters.*Skipped/ })).toBeVisible())
    await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
    await waitFor(() => expect(onReadChaptersSave).toHaveBeenCalledWith(expect.objectContaining({ unreadOnly: true })))
  },
}

export const VolumeReleasesMissingSearchWithVolumeSearchOff: Story = {
  render: () => <VolumeReleasesSection />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/upgrades'), () => HttpResponse.json({ ...upgradeSettings, volumeSearch: false }))),
  },
  play: async ({ canvas }) => {
    const missing = await canvas.findByRole('switch', { name: /^Search releases for chapters no source has/ })
    await waitFor(() => expect(missing).toBeChecked())
    await expect(missing).toBeEnabled()
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Minimum seeders/ })).toBeEnabled())
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Auto-grab size limit/ })).toBeDisabled())
  },
}

/** Turning volume search off with one of its pages open locks that page's fields too. */
export const VolumeReleasesSearchOffLocksOpenPage: Story = {
  render: () => <VolumeReleasesSection />,
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Search limits/)
    const perRun = await canvas.findByRole('textbox', { name: 'Volume searches per run' })
    await waitFor(() => expect(perRun).toBeEnabled())
    await userEvent.click(canvas.getByRole('switch', { name: /^Search for volume releases/ }))
    await waitFor(() => expect(perRun).toBeDisabled())
  },
}

const onUpgradeSave = fn()

export const VolumeReleasesSaveMinimumSeeders: Story = {
  render: () => <VolumeReleasesSection />,
  parameters: {
    msw: settingsMsw(
      http.put(api('/settings/upgrades'), async ({ request }) => {
        const body = await request.json()
        onUpgradeSave(body)
        return HttpResponse.json(body)
      }),
    ),
  },
  beforeEach: () => onUpgradeSave.mockClear(),
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Minimum seeders/)
    const field = await canvas.findByRole('textbox', { name: 'Minimum seeders' })
    await waitFor(() => expect(field).toHaveValue('1'))
    await userEvent.clear(field)
    await userEvent.type(field, '5')
    await userEvent.click(canvas.getByRole('button', { name: /^Back/ }))
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Minimum seeders.*5/ })).toBeVisible())
    await userEvent.click(await canvas.findByRole('switch', { name: /^Search releases for chapters no source has/ }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
    await waitFor(() =>
      expect(onUpgradeSave).toHaveBeenCalledWith(
        expect.objectContaining({ torrentMinSeeders: 5, missingSearch: false }),
      ),
    )
  },
}

export const Indexer: Story = {
  render: () => <IndexerSection />,
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('checkbox', { name: 'Nyaa Mirror' })).toBeChecked())
    await waitFor(() => expect(canvas.getByRole('checkbox', { name: 'Tokyo Archive (disabled in Prowlarr)' })).not.toBeChecked())
    await waitFor(() => expect(canvas.getByRole('checkbox', { name: 'Fakebay' })).toBeChecked())
  },
}

export const IndexerNotConfigured: Story = {
  render: () => <IndexerSection />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/indexer'), () => HttpResponse.json({ ...indexerProwlarr, url: null, apiKey: null }))),
  },
  play: async ({ canvas }) => {
    const backend = await canvas.findByLabelText('Indexer', { selector: 'input' })
    await waitFor(() => expect(backend).toHaveValue('Prowlarr'))
    await expect(canvas.queryByRole('checkbox', { name: 'Nyaa Mirror' })).toBeNull()
  },
}

export const IndexerListFailed: Story = {
  render: () => <IndexerSection />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/indexer/indexers'), () => failWith(502, 'Prowlarr refused the API key.'))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Could not load indexers from Prowlarr/)).toBeVisible()
  },
}

export const IndexerSwitchBackend: Story = {
  render: () => <IndexerSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/indexer'), ({ request }) => {
        const backend = new URL(request.url).searchParams.get('backend')
        return HttpResponse.json(backend === 'jackett' ? indexerJackett : indexerProwlarr)
      }),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByLabelText('Indexer', { selector: 'input' }))
    await userEvent.click(await within(document.body).findByRole('option', { name: 'Jackett' }))
    await expect(await canvas.findByText(/Save to switch to Jackett/)).toBeVisible()
  },
}

const afterSeeding = (...overrides: Parameters<typeof settingsMsw>) =>
  settingsMsw(
    ...overrides,
    http.get(api('/settings/download'), () => HttpResponse.json({ ...downloadSettings, removeCompleted: 'afterseeding' })),
  )

export const DownloadClientRemovesAfterSeeding: Story = {
  render: () => <DownloadClientCard />,
  parameters: { msw: afterSeeding() },
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Stalled torrents.*Given up after 1 hour/ })).toBeVisible())
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Finished torrents.*removed after seeding/ })).toBeVisible())
    await openRow(canvas, userEvent, /^Finished torrents/)
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Seed ratio' })).toHaveValue('2'))
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Seeding time (minutes)' })).toHaveValue('4320'))
    await expect(canvas.getByRole('radio', { name: 'After seeding' })).toBeChecked()
  },
}

export const DownloadClientRemovesRightAfterImport: Story = {
  render: () => <DownloadClientCard />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/download'), () => HttpResponse.json({ ...downloadSettings, removeCompleted: 'afterimport' })),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Finished torrents/)
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Right after import' })).toBeChecked())
    await expect(canvas.queryByRole('textbox', { name: 'Seed ratio' })).toBeNull()
  },
}

const onLifecycleSave = fn()

export const DownloadClientSeedTargetSaves: Story = {
  render: () => <DownloadClientCard />,
  parameters: {
    msw: afterSeeding(
      http.put(api('/settings/downloadclient/lifecycle'), async ({ request }) => {
        const body = await request.json()
        onLifecycleSave(body)
        return HttpResponse.json(body)
      }),
    ),
  },
  beforeEach: () => onLifecycleSave.mockClear(),
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Finished torrents/)
    const ratio = await canvas.findByRole('textbox', { name: 'Seed ratio' })
    await waitFor(() => expect(ratio).toHaveValue('2'))
    await userEvent.clear(ratio)
    await userEvent.type(ratio, '1.5')
    await expect(await canvas.findByText('Unsaved')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(onLifecycleSave).toHaveBeenCalledWith({ stallHours: 1, seedRatio: 1.5, seedMinutes: 4320 }))
  },
}

export const DownloadClientWithoutSeedTargets: Story = {
  render: () => <DownloadClientCard />,
  parameters: {
    msw: afterSeeding(
      http.get(api('/settings/downloadclient/lifecycle'), () =>
        HttpResponse.json({ stallHours: 0, seedRatio: null, seedMinutes: null })),
      http.post(api('/settings/downloadclient/lifecycle/import'), () =>
        HttpResponse.json({ seedRatio: null, seedMinutes: null, found: false })),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Stalled torrents.*Off/ })).toBeVisible())
    await openRow(canvas, userEvent, /^Finished torrents/)
    await expect(await canvas.findByText('With no target, torrents stay in the client after import.')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Read from qBittorrent' }))
    await expect(
      await within(document.body).findByText('qBittorrent has no seed limits set, so there are no targets'),
    ).toBeVisible()
  },
}

export const DownloadClientTransmissionHasNoSeedTime: Story = {
  render: () => <DownloadClientCard />,
  parameters: {
    msw: afterSeeding(
      http.get(api('/settings/downloadclient'), () =>
        HttpResponse.json({ kind: 'transmission', url: 'http://192.168.1.20:9091', username: null, password: null, label: null, pathMapFrom: null, pathMapTo: null }),
      ),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Finished torrents/)
    await expect(await canvas.findByText('Transmission has no seeding time limit to read.')).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Read from Transmission' })).toBeVisible()
  },
}

export const DownloadClientOpensDeclinedReleases: Story = {
  render: () => <DownloadClientCard />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Declined releases' }))
    const modal = within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Declined releases' }))
    await expect(await modal.findByText('Lanterns Over Kasumi v01-10 (2023) (Digital) (Paperlamp)')).toBeVisible()
  },
}
