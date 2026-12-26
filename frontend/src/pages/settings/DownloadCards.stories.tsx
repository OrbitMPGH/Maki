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
import { expectSavedAtOnce, recordServer } from '../../../.storybook/mocks/record'
import type { DownloadSettings, ReadFileCleanupSettings } from '../../api/hooks'
import type { UpgradeSettings } from '../../api/upgrades'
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

// Away from every default the server falls back to, so a save that drops a field is caught.
const queue = recordServer<DownloadSettings>('/settings/download', {
  concurrentChapters: 3,
  retryEnabled: true,
  retryMaxAttempts: 7,
  smartDownloadChaptersLeft: 4,
  smartDownloadChapters: 12,
  itemTimeoutMinutes: 45,
  useHardlinks: false,
  bulkHoldThreshold: 9,
  strayChapterLimit: 33,
  sourceOrder: 'quality',
  scoutOnMatch: true,
  adaptiveRefresh: false,
  removeCompleted: 'afterseeding',
  removeData: false,
  volumeFirst: true,
  sourceDiscovery: false,
  volumeSubstitution: true,
})
const onQueue = { parameters: { msw: settingsMsw(...queue.handlers) }, beforeEach: queue.reset }

const manySources = Array.from({ length: 11 }, (_, i) => ({
  ...sources[0],
  name: `site-${i + 1}`,
  displayName: `Site ${i + 1}`,
  seriesCount: i,
  notAnswering: i === 7 || i === 9,
}))

const cleanup = recordServer<ReadFileCleanupSettings>('/settings/readcleanup', { enabled: false, days: 21, keepLast: false })
const onCleanup = { parameters: { msw: settingsMsw(...cleanup.handlers) }, beforeEach: cleanup.reset }

const scan = recordServer<UpgradeSettings>('/settings/upgrades', {
  enabled: true,
  defaultProfileId: 2,
  scanHour: 6,
  maxPerDay: 40,
  maxProbesPerRun: 80,
  quietPeriodDays: 3,
  trashRetentionDays: 30,
  scanIncognito: false,
  volumeSearch: true,
  torrentAutoGrabMaxBytes: 800 * 1024 * 1024,
  volumeMissingTolerance: 5,
  volumeSearchesPerRun: 20,
  proposalExpiryDays: 60,
  autoApprove: true,
  autoApproveMaxBytes: 4096 * 1024 * 1024,
  missingSearch: false,
  torrentMinSeeders: 4,
  unreadOnly: true,
})
const onScan = { parameters: { msw: settingsMsw(...scan.handlers) }, beforeEach: scan.reset }

export const DownloadQueueEditShowsSave: Story = {
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^What is queued by itself/)
    const field = await canvas.findByRole('textbox', { name: 'Auto-queue limit' })
    await waitFor(() => expect(field).toHaveValue('5'))
    await userEvent.clear(field)
    await userEvent.type(field, '8')
    await expect(await canvas.findByText('Auto-queue limit is not saved')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Discard' }))
    await waitFor(() => expect(field).toHaveValue('5'))
    await expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull()
  },
}

/** Typed numbers wait, and Save sends them in the record as the server has it. */
export const DownloadQueueSave: Story = {
  ...onQueue,
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^What is queued by itself/)
    const field = await canvas.findByRole('textbox', { name: 'Auto-queue limit' })
    await waitFor(() => expect(field).toHaveValue('9'))
    await userEvent.clear(field)
    await userEvent.type(field, '15')
    const before = queue.stored()
    await expect(queue.sent).toHaveLength(0)
    await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
    await waitFor(() => expect(queue.sent).toEqual([{ ...before, bulkHoldThreshold: 15 }]))
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
  },
}

/** A switch that saves at once leaves a number still being typed alone, and does not send it. */
export const DownloadQueueSwitchLeavesTypedNumber: Story = {
  ...onQueue,
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^What is queued by itself/)
    const field = await canvas.findByRole('textbox', { name: 'Auto-queue limit' })
    await waitFor(() => expect(field).toHaveValue('9'))
    await userEvent.clear(field)
    await userEvent.type(field, '15')
    const quiet = canvas.getByRole('switch', { name: 'Check quiet series less often' })
    await expectSavedAtOnce({ canvas, userEvent }, queue, () => userEvent.click(quiet), { adaptiveRefresh: true })
    await expect(field).toHaveValue('15')
    // The rows say what is stored, so the number still being typed only shows as not saved.
    await userEvent.click(canvas.getByRole('button', { name: /^Back/ }))
    await expect(await canvas.findByRole('button', { name: /^What is queued by itself Up to 9 new chapters/ })).toBeVisible()
    await expect(canvas.getByText('Auto-queue limit is not saved')).toBeVisible()
  },
}

/** Several presses on the stepper are one save. */
export const DownloadQueueChaptersAtOnce: Story = {
  ...onQueue,
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Speed and retries/)
    const chapters = within(await canvas.findByRole('group', { name: 'Chapters at once' }))
    const more = chapters.getByRole('button', { name: 'Increase' })
    await waitFor(() => expect(more).toBeEnabled())
    await expectSavedAtOnce(
      { canvas, userEvent },
      queue,
      async () => {
        await userEvent.click(more)
        await userEvent.click(more)
      },
      { concurrentChapters: 5 },
    )
  },
}

/** Retries at 0 switches retrying off and keeps the stored number. */
export const DownloadQueueRetriesOff: Story = {
  ...onQueue,
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Speed and retries/)
    const retries = within(await canvas.findByRole('group', { name: 'Retries' }))
    const fewer = retries.getByRole('button', { name: 'Decrease' })
    await waitFor(() => expect(fewer).toBeEnabled())
    const before = queue.stored()
    for (let i = 0; i < 7; i++) await userEvent.click(fewer)
    await expect(retries.getByText('Off')).toBeVisible()
    await waitFor(() => expect(queue.sent).toEqual([{ ...before, retryEnabled: false }]))
  },
}

export const DownloadQueueSwitchNotSaved: Story = {
  ...onQueue,
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^What is queued by itself/)
    const quiet = await canvas.findByRole('switch', { name: 'Check quiet series less often' })
    await waitFor(() => expect(quiet).toBeEnabled())
    queue.fail()
    await userEvent.click(quiet)
    await expect(await canvas.findByText('Not saved. The disk is full')).toBeVisible()
    await expect(quiet).not.toBeChecked()
    await userEvent.click(canvas.getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(queue.stored().adaptiveRefresh).toBe(true))
  },
}

export const DownloadQueueRangeErrorOnField: Story = {
  parameters: {
    msw: settingsMsw(
      http.put(api('/settings/download'), () =>
        failWith(400, 'The auto-queue limit must be between 0 and 1000.', 'error.settings.bulkHoldRange'),
      ),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^What is queued by itself/)
    const field = await canvas.findByRole('textbox', { name: 'Auto-queue limit' })
    await waitFor(() => expect(field).toHaveValue('5'))
    await userEvent.clear(field)
    await userEvent.type(field, '8')
    // Saved from the first page, the refusal opens the field's page and shows under the field.
    await userEvent.click(canvas.getByRole('button', { name: /^Back/ }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
    const refused = await canvas.findByRole('textbox', { name: 'Auto-queue limit' })
    await waitFor(() => expect(refused).toHaveAttribute('aria-invalid', 'true'))
    await expect(canvas.getByText('The auto-queue limit must be between 0 and 1000.')).toBeVisible()
    await expect(canvas.getByRole('alert')).toHaveTextContent('Not saved.')
    // Discard puts the saved value back and clears the error, which stays gone when the same value is typed again.
    await userEvent.click(canvas.getByRole('button', { name: 'Discard' }))
    await waitFor(() => expect(refused).not.toHaveAttribute('aria-invalid', 'true'))
    await userEvent.clear(refused)
    await userEvent.type(refused, '8')
    await expect(refused).not.toHaveAttribute('aria-invalid', 'true')
  },
}

export const DownloadQueueNoTimeout: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/settings/download'), () => HttpResponse.json({ ...downloadSettings, itemTimeoutMinutes: 0, bulkHoldThreshold: 0, strayChapterLimit: 0 }))),
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Speed and retries.*no time limit/ })).toBeVisible())
    await waitFor(() =>
      expect(canvas.getByRole('button', { name: 'What is queued by itself Every new chapter, no jump left out' })).toBeVisible(),
    )
  },
}

export const StrayChapterLimit: Story = {
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^What is queued by itself.*jumps over 20 left out/ })).toBeVisible())
    await openRow(canvas, userEvent, /^What is queued by itself/)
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
    await expect(canvas.getByRole('textbox', { name: 'Days after reading' })).toHaveValue('14')
  },
}

/** Turning it on deletes files, so nothing is sent before Save. */
export const ReadFileCleanupWaitsForSave: Story = {
  ...onCleanup,
  render: () => <ReadFileCleanupSection />,
  play: async ({ canvas, userEvent }) => {
    const toggle = await canvas.findByRole('switch', { name: 'Delete read chapters for every series' })
    await waitFor(() => expect(toggle).toBeEnabled())
    await userEvent.click(toggle)
    await expect(await canvas.findByText('Delete read chapters for every series is not saved')).toBeVisible()
    // Another switch in the card saves without it.
    await expectSavedAtOnce(
      { canvas, userEvent },
      cleanup,
      () => userEvent.click(canvas.getByRole('switch', { name: "Keep each reader's last read chapter" })),
      { keepLast: true },
    )
    await expect(cleanup.stored().enabled).toBe(false)
    await expect(toggle).toBeChecked()
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(cleanup.stored()).toEqual({ enabled: true, days: 21, keepLast: false }))
  },
}

const languages = recordServer('/settings/sources/languages', sourceLanguages)

export const LanguagesSaveAtOnce: Story = {
  render: () => <SourceLanguageSection />,
  parameters: { msw: settingsMsw(...languages.handlers) },
  beforeEach: languages.reset,
  play: async ({ canvas, userEvent }) => {
    const add = await canvas.findByRole('button', { name: 'Add French' })
    await expectSavedAtOnce({ canvas, userEvent }, languages, () => userEvent.click(add), {
      order: ['en', 'es', 'pt-br', 'ja', 'fr', 'de'],
      disabled: ['de'],
    })
    await expect(await canvas.findByRole('button', { name: 'Add French' })).toBeVisible()
  },
}

/** A saved set with every language off says so until one is added back. */
export const LanguagesNoneEnabled: Story = {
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
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/download'), () => HttpResponse.json({ ...downloadSettings, sourceOrder: 'quality' })),
    ),
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Best measured quality' })).toBeChecked())
    const tiles = await canvas.findAllByRole('listitem')
    // The measured quality decides, so the most used comes first and none has a number.
    await expect(tiles.map((tile) => tile.querySelector('.source-tile-text')?.textContent)).toEqual([
      'MangaDex41 series',
      'Comick22 series',
      'Shonen Plaza9 series',
      'Lantern Reader (EN)6 series',
      'Asura Scans4 series',
    ])
    await expect(canvas.getByText('3 off')).toBeVisible()
    await expect(await canvas.findByText(/Covers \d+ languages/)).toBeVisible()
  },
}

/** By priority the tiles stand in that order, numbered, and more than eight end in a count. */
export const SourcesByPriority: Story = {
  render: () => <SourcePrioritySection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/download'), () => HttpResponse.json({ ...downloadSettings, sourceOrder: 'manual' })),
      http.get(api('/search/sources'), () => HttpResponse.json(manySources)),
      http.get(api('/settings/sources/priority'), () =>
        HttpResponse.json({ order: manySources.map((s) => s.name), disabled: ['site-11'] }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await waitFor(async () => {
      const tiles = canvas.getAllByRole('listitem')
      await expect(tiles).toHaveLength(8)
      await expect(tiles[0]).toHaveTextContent('1Site 10 series')
      await expect(tiles[7]).toHaveTextContent('8Site 8Not answering')
    })
    await expect(canvas.getByText('2 more enabled, 1 off')).toBeVisible()
    await expect(canvas.getByText('1 more not answering')).toBeVisible()
  },
}

export const SourcesFailed: Story = {
  render: () => <SourcePrioritySection />,
  parameters: { msw: settingsMsw(http.get(api('/search/sources'), () => failWith(500))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load the sources")).toBeVisible()
    await expect(canvas.getByRole('switch', { name: 'Look for new sources' })).toBeInTheDocument()
  },
}

/** A tile opens Manage sources with that source in sight and its switch focused. */
export const SourcesTileOpensItsSource: Story = {
  render: () => <SourcePrioritySection />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /Asura Scans/ }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await waitFor(() => expect(within(dialog).getByRole('switch', { name: 'Enable Asura Scans' })).toHaveFocus())
  },
}

export const SourcesWholeVolumes: Story = {
  ...onQueue,
  render: () => <SourcePrioritySection />,
  play: async ({ canvas, userEvent }) => {
    await waitFor(() =>
      expect(canvas.getByRole('button', { name: 'Whole volumes Releases first, and instead of chapters' })).toBeVisible(),
    )
    await openRow(canvas, userEvent, /^Whole volumes/)
    const first = await canvas.findByRole('switch', { name: 'Look for volume releases first' })
    await expectSavedAtOnce({ canvas, userEvent }, queue, () => userEvent.click(first), { volumeFirst: false })
    const instead = canvas.getByRole('switch', { name: 'Download a volume instead of its chapters' })
    await expectSavedAtOnce({ canvas, userEvent }, queue, () => userEvent.click(instead), { volumeSubstitution: false })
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

export const SourcesSaveAtOnce: Story = {
  ...onQueue,
  render: () => <SourcePrioritySection />,
  play: async ({ canvas, userEvent }) => {
    const manual = await canvas.findByRole('radio', { name: 'Your priority order' })
    await waitFor(() => expect(manual).toBeEnabled())
    await expectSavedAtOnce({ canvas, userEvent }, queue, () => userEvent.click(manual), { sourceOrder: 'manual' })
  },
}

export const SourcesSwitchNotSaved: Story = {
  ...onQueue,
  render: () => <SourcePrioritySection />,
  play: async ({ canvas, userEvent }) => {
    const discovery = await canvas.findByRole('switch', { name: 'Look for new sources' })
    await waitFor(() => expect(discovery).toBeEnabled())
    queue.fail()
    await userEvent.click(discovery)
    await expect(await canvas.findByText('Not saved. The disk is full')).toBeVisible()
    await expect(discovery).not.toBeChecked()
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
    await waitFor(() => expect(canvas.getByRole('combobox', { name: 'Default profile' })).toHaveValue('Balanced'))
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

export const UpgradeScanSkipReadChapters: Story = {
  ...onScan,
  render: () => <UpgradeScanSection />,
  play: async ({ canvas, userEvent }) => {
    const read = await canvas.findByRole('combobox', { name: 'Read chapters' })
    await waitFor(() => expect(read).toHaveValue('Skipped'))
    await expectSavedAtOnce(
      { canvas, userEvent },
      scan,
      async () => {
        await userEvent.click(read)
        await userEvent.click(await within(document.body).findByRole('option', { name: 'Scanned' }))
      },
      { unreadOnly: false },
    )
  },
}

export const UpgradeScanNoDefaultProfile: Story = {
  ...onScan,
  render: () => <UpgradeScanSection />,
  play: async ({ canvas, userEvent }) => {
    const profile = await canvas.findByRole('combobox', { name: 'Default profile' })
    await waitFor(() => expect(profile).toBeEnabled())
    await expectSavedAtOnce(
      { canvas, userEvent },
      scan,
      async () => {
        await userEvent.click(profile)
        await userEvent.click(await within(document.body).findByRole('option', { name: 'None' }))
      },
      { defaultProfileId: null },
    )
  },
}

export const VolumeReleasesMissingSearchWithVolumeSearchOff: Story = {
  render: () => <VolumeReleasesSection />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/upgrades'), () => HttpResponse.json({ ...upgradeSettings, volumeSearch: false }))),
  },
  play: async ({ canvas }) => {
    const missing = await canvas.findByRole('switch', { name: /^Search releases for chapters no source has/ })
    await waitFor(() => expect(missing).toBeEnabled())
    await expect(missing).toBeChecked()
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Minimum seeders/ })).toBeEnabled())
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Auto-grab size limit/ })).toBeDisabled())
    await expect(canvas.getByRole('switch', { name: 'Approve volume releases automatically' })).toBeDisabled()
    await expect(canvas.getAllByText('Needs Search for volume releases.').length).toBeGreaterThan(1)
  },
}

export const VolumeReleasesSaveAtOnce: Story = {
  ...onScan,
  render: () => <VolumeReleasesSection />,
  play: async ({ canvas, userEvent }) => {
    const approve = await canvas.findByRole('switch', { name: 'Approve volume releases automatically' })
    await waitFor(() => expect(approve).toBeEnabled())
    await expectSavedAtOnce({ canvas, userEvent }, scan, () => userEvent.click(approve), { autoApprove: false })
  },
}

/** Shown in MB, stored in bytes. */
export const VolumeReleasesSaveNumbers: Story = {
  ...onScan,
  render: () => <VolumeReleasesSection />,
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Minimum seeders/)
    const seeders = await canvas.findByRole('textbox', { name: 'Minimum seeders' })
    await waitFor(() => expect(seeders).toHaveValue('4'))
    await userEvent.clear(seeders)
    await userEvent.type(seeders, '5')
    await userEvent.click(canvas.getByRole('button', { name: /^Back/ }))
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Minimum seeders.*5/ })).toBeVisible())
    await openRow(canvas, userEvent, /^Auto-grab size limit/)
    const size = await canvas.findByRole('textbox', { name: 'Auto-grab size limit' })
    await waitFor(() => expect(size).toHaveValue('800 MB'))
    await userEvent.clear(size)
    await userEvent.type(size, '600')
    await expect(await canvas.findByText('2 changes are not saved')).toBeVisible()
    const before = scan.stored()
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() =>
      expect(scan.sent).toEqual([
        { ...before, torrentMinSeeders: 5, torrentAutoGrabMaxBytes: 600 * 1024 * 1024 },
      ]),
    )
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
  },
}

const noIndexer = http.get(api('/settings/indexer'), () => HttpResponse.json({ ...indexerProwlarr, url: null, apiKey: null }))
const noClient = http.get(api('/settings/downloadclient'), () =>
  HttpResponse.json({ kind: null, url: null, username: null, password: null, label: null, pathMapFrom: null, pathMapTo: null }),
)
const scanOff = recordServer<UpgradeSettings>('/settings/upgrades', { ...scan.stored(), enabled: false })

export const VolumeReleasesWaitsForThree: Story = {
  render: () => <VolumeReleasesSection />,
  parameters: { msw: settingsMsw(noIndexer, noClient, ...scanOff.handlers) },
  beforeEach: scanOff.reset,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Waiting for 3 things')).toBeVisible()
    await expect(canvas.getByText('No indexer')).toBeVisible()
    await expect(canvas.getByText('No download client')).toBeVisible()
    const [indexer, client] = canvas.getAllByRole('link', { name: 'Set up' })
    await expect(indexer).toHaveAttribute('href', '/settings?tab=downloads&s=indexer')
    await expect(client).toHaveAttribute('href', '/settings?tab=downloads&s=downloadclient')
    await expect(canvas.getByText('The daily scan is off')).toBeVisible()
    await expect(canvas.getByText(/^Linked sources that host volumes/)).toBeVisible()
  },
}

/** Its own line turns the scan on, and answers there. */
export const VolumeReleasesTurnsTheScanOn: Story = {
  render: () => <VolumeReleasesSection />,
  parameters: { msw: settingsMsw(...scanOff.handlers) },
  beforeEach: scanOff.reset,
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Waiting for 1 thing')).toBeVisible()
    await expect(canvas.queryByText(/^Linked sources that host volumes/)).toBeNull()
    const turnOn = canvas.getByRole('button', { name: 'Turn on the daily scan' })
    await expectSavedAtOnce({ canvas, userEvent }, scanOff, () => userEvent.click(turnOn), { enabled: true })
    await expect(await canvas.findByText('The daily scan is off')).toBeVisible()
  },
}

export const VolumeReleasesWaitsForNothing: Story = {
  ...onScan,
  render: () => <VolumeReleasesSection />,
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('switch', { name: 'Search for volume releases' })).toBeEnabled())
    await expect(canvas.queryByText(/^Waiting for/)).toBeNull()
    await expect(canvas.queryByRole('link', { name: 'Set up' })).toBeNull()
    await expect(canvas.queryByText('The daily scan is off')).toBeNull()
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
    await expect(await canvas.findByText('Seed ratio is not saved')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(onLifecycleSave).toHaveBeenCalledWith({ stallHours: 1, seedRatio: 1.5, seedMinutes: 4320 }))
  },
}

/** The switches on this page save at once, each beside itself. */
export const DownloadClientSwitchesSaveAtOnce: Story = {
  ...onQueue,
  render: () => <DownloadClientCard />,
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Finished torrents/)
    const remove = await canvas.findByRole('switch', { name: 'Remove torrents from the download client after import' })
    await waitFor(() => expect(remove).toBeChecked())
    await expectSavedAtOnce({ canvas, userEvent }, queue, () => userEvent.click(remove), { removeCompleted: 'never' })
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'After seeding' })).toBeChecked())
  },
}

/** Two rows, one stored value: only the newest change can be undone, so removal stays off. */
export const DownloadClientOneUndoForRemoval: Story = {
  ...onQueue,
  render: () => <DownloadClientCard />,
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Finished torrents/)
    const remove = await canvas.findByRole('switch', { name: 'Remove torrents from the download client after import' })
    await waitFor(() => expect(remove).toBeChecked())
    await userEvent.click(canvas.getByRole('radio', { name: 'Right after import' }))
    await waitFor(() => expect(queue.stored().removeCompleted).toBe('afterimport'))
    await userEvent.hover(await canvas.findByRole('button', { name: 'Undo' }))
    await userEvent.click(remove)
    await waitFor(() => expect(queue.stored().removeCompleted).toBe('never'))
    // Gone at once, not only when its two seconds are over.
    const when = canvas.getByRole('radio', { name: 'After seeding' }).closest<HTMLElement>('.setting-row')!
    await expect(within(when).queryByRole('button', { name: 'Undo' })).toBeNull()
    await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(queue.stored().removeCompleted).toBe('afterimport'))
    await waitFor(() => expect(remove).toBeChecked())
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
