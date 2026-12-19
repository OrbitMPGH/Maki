import type { ComponentType } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http, HttpResponse, type HttpHandler } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failApi, getFail, getJson, postJson, spyJson } from '../../../.storybook/mocks/api'
import * as d from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, calledWith, clickBtn, clickRole, isChecked, isDisabled, isEnabled, noRole, noText, openDialog, seeRole,
  seeText, textPlay, withMaxWidth, type ClickUser, type Scope, type TextMatch,
} from '../../../.storybook/storyHelpers'
import {
  DownloadClientCard, DownloadQueueSection, FlareSolverrCard, IndexerSection, ReadFileCleanupSection,
  SourceLanguageSection, SourcePrioritySection, SourceProxyCard, UpgradeScanSection, VolumeReleasesSection,
} from './DownloadCards'

const meta = {
  component: DownloadQueueSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(860)],
} satisfies Meta<typeof DownloadQueueSection>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
type EditUser = ClickUser & { clear: (el: Element) => Promise<void>; type: (el: Element, text: string) => Promise<void> }

const msw = (...h: HttpHandler[]) => (h.length ? { parameters: { msw: settingsMsw(...h) } } : {})
const make = (Comp?: ComponentType) => (fnPlay: (ctx: PlayCtx) => Promise<unknown>, ...h: HttpHandler[]): Story => ({
  ...(Comp ? { render: () => <Comp /> } : {}),
  ...msw(...h),
  play: async (ctx) => { await fnPlay(ctx) },
})
const spyStory = (
  Comp: ComponentType | undefined, path: string,
  fnPlay: (ctx: PlayCtx, spy: ReturnType<typeof fn>) => Promise<unknown>,
  ...extra: HttpHandler[]
): Story => {
  const spy = fn()
  return {
    ...(Comp ? { render: () => <Comp /> } : {}),
    ...msw(spyJson('put', path, (b) => spy(b)), ...extra),
    beforeEach: () => spy.mockClear(),
    play: async (ctx) => { await fnPlay(ctx, spy) },
  }
}
const hasVal = (s: Scope, role: string, name: TextMatch, v: string) => waitFor(() => expect(s.getByRole(role, { name })).toHaveValue(v))
const labelVal = (s: Scope, label: TextMatch, v: string, opts?: Parameters<Scope['getByLabelText']>[1]) =>
  waitFor(() => expect(s.getByLabelText(label, opts)).toHaveValue(v))

async function openRow(c: Scope, u: ClickUser, row: RegExp) {
  const btn = await c.findByRole('button', { name: row })
  await waitFor(() => expect(btn).toBeEnabled())
  await u.click(btn)
  await c.findByRole('button', { name: /^Back/ })
}
async function editConcurrent(c: Scope, u: EditUser, value: string) {
  await seeRole(c, 'button', /^Chapters at once.*2/)
  await openRow(c, u, /^Chapters at once/)
  const field = await c.findByRole('textbox', { name: 'Concurrent chapter downloads' })
  await waitFor(() => expect(field).toHaveValue('2'))
  await u.clear(field)
  await u.type(field, value)
  return field
}
async function testUrl(c: Scope, u: ClickUser, url: string) {
  await hasVal(c, 'textbox', 'URL', url)
  await clickBtn(c, u, 'Test')
}

const emptyClient = { kind: null, url: null, username: null, password: null, label: null, pathMapFrom: null, pathMapTo: null }
const getDl = (patch: Partial<typeof d.downloadSettings>) => getJson('/settings/download', { ...d.downloadSettings, ...patch })
const getUpgrades = (patch: Partial<typeof d.upgradeSettings>) => getJson('/settings/upgrades', { ...d.upgradeSettings, ...patch })
const getClient = (patch: Record<string, unknown> = {}) => getJson('/settings/downloadclient', { ...emptyClient, ...patch })
const afterSeeding = (...h: HttpHandler[]) => [...h, getDl({ removeCompleted: 'afterseeding' })]

const queue = make()
export const DownloadQueueEditShowsSave = queue(async ({ canvas, userEvent }) => {
  const field = await editConcurrent(canvas, userEvent, '4')
  await seeText(canvas, 'Unsaved')
  await clickBtn(canvas, userEvent, 'Discard')
  await waitFor(() => expect(field).toHaveValue('2'))
  await noText(canvas, 'Unsaved')
})
export const DownloadQueueSave = spyStory(undefined, '/settings/download', async ({ canvas, userEvent }, spy) => {
  await editConcurrent(canvas, userEvent, '3')
  await clickBtn(canvas, userEvent, 'Save')
  await seeText(bodyOf(), 'Saved')
  await calledWith(spy, { ...d.downloadSettings, concurrentChapters: 3 })
})
export const DownloadQueueSaveRejected = queue(async ({ canvas, userEvent }) => {
  await editConcurrent(canvas, userEvent, '3')
  await clickBtn(canvas, userEvent, 'Save')
  await isEnabled(canvas, 'button', 'Save')
  await seeText(canvas, 'Unsaved')
  await noText(bodyOf(), 'Saved')
}, failApi('put', '/settings/download', 400, 'Concurrent downloads must be between 1 and 8.'))
export const DownloadQueueRangeErrorOnField = queue(async ({ canvas, userEvent }) => {
  await editConcurrent(canvas, userEvent, '3')
  await clickBtn(canvas, userEvent, /^Back/)
  await clickBtn(canvas, userEvent, 'Save')
  const refused = await canvas.findByRole('textbox', { name: 'Concurrent chapter downloads' })
  await waitFor(() => expect(refused).toHaveAttribute('aria-invalid', 'true'))
  await seeText(canvas, 'Concurrent downloads must be between 1 and 8.')
  await new Promise((r) => setTimeout(r, 400))
  await expect(bodyOf().getAllByText('Concurrent downloads must be between 1 and 8.')).toHaveLength(1)
  await clickBtn(canvas, userEvent, 'Discard')
  await waitFor(() => expect(refused).not.toHaveAttribute('aria-invalid', 'true'))
  await userEvent.clear(refused)
  await userEvent.type(refused, '3')
  await expect(refused).not.toHaveAttribute('aria-invalid', 'true')
}, failApi('put', '/settings/download', 400, 'Concurrent downloads must be between 1 and 8.', 'error.settings.concurrentDownloadsRange'))
export const DownloadQueueNoTimeout = queue(async ({ canvas }) => {
  await seeRole(canvas, 'button', /^Time limit per chapter.*No limit/)
  await seeRole(canvas, 'button', /^Auto-queue limit.*Always queue/)
}, getDl({ itemTimeoutMinutes: 0, bulkHoldThreshold: 0 }))
export const SmartDownload = queue(async ({ canvas, userEvent }) => {
  await seeRole(canvas, 'button', /^Smart download.*Fetch 10/)
  await openRow(canvas, userEvent, /^Smart download/)
  await hasVal(canvas, 'textbox', 'Fetch more when unread chapters drop to', '5')
  await hasVal(canvas, 'textbox', 'Chapters to fetch each time', '10')
})

const cleanup = make(ReadFileCleanupSection)
export const ReadFileCleanupOff = cleanup(({ canvas }) => isChecked(canvas, 'switch', /^Delete read chapters for every series/, false))
export const ReadFileCleanupOn = cleanup(async ({ canvas }) => {
  await isChecked(canvas, 'switch', /^Delete read chapters for every series/)
  await seeRole(canvas, 'button', /^Days after reading.*14 days/)
}, getJson('/settings/readcleanup', { ...d.readFileCleanup, enabled: true, days: 14 }))

const langs = make(SourceLanguageSection)
export const LanguagesToggleMarksUnsaved = langs(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Add French')
  await seeText(canvas, 'Unsaved')
  await seeRole(canvas, 'button', 'Remove French')
})
export const LanguagesNoneEnabledBlocksSave = langs(async ({ canvas, userEvent }) => {
  await seeText(canvas, 'At least one language must stay enabled.')
  await clickBtn(canvas, userEvent, 'Add French')
  await waitFor(() => expect(canvas.queryByText('At least one language must stay enabled.')).toBeNull())
  await isEnabled(canvas, 'button', 'Save')
}, getJson('/settings/sources/languages', { ...d.sourceLanguages, order: ['en', 'fr'], disabled: ['en', 'fr'] }))
export const LanguagesKeepFocus = langs(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Add French')
  await waitFor(() => expect(canvas.getByRole('button', { name: 'Remove French' })).toHaveFocus())
  await clickBtn(canvas, userEvent, 'Remove French')
  await waitFor(() => expect(canvas.getByRole('button', { name: 'Add French' })).toHaveFocus())
})
export const LanguagesKeepsTheLastOne = langs(
  ({ canvas }) => isDisabled(canvas, 'button', 'Remove English'),
  getJson('/settings/sources/languages', { ...d.sourceLanguages, order: ['en'], disabled: [] }),
)

const sourcesCard = make(SourcePrioritySection)
export const Sources = sourcesCard(textPlay(/of 8 sources enabled/, /Covers \d+ languages/))
export const SourcesPickByQuality = sourcesCard(async ({ canvas, userEvent }) => {
  await canvas.findByText(/of 8 sources enabled/)
  await clickRole(canvas, userEvent, 'radio', 'Best measured quality')
  await seeText(canvas, 'Unsaved')
})
export const SourcesManageOpensModal = sourcesCard(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Manage sources')
  const dlg = await bodyOf(canvasElement).findByRole('dialog')
  await waitFor(() => expect(dlg).toBeVisible())
})

const flare = make(FlareSolverrCard)
export const FlareSolverr = flare(({ canvas }) => hasVal(canvas, 'textbox', 'URL', 'http://192.168.1.10:8191'))
export const FlareSolverrTest = flare(async ({ canvas, userEvent }) => {
  await testUrl(canvas, userEvent, 'http://192.168.1.10:8191')
  await seeText(bodyOf(), 'FlareSolverr is reachable')
})
export const FlareSolverrUnreachable = flare(async ({ canvas, userEvent }) => {
  await testUrl(canvas, userEvent, 'http://192.168.1.10:8191')
  await isEnabled(canvas, 'button', 'Test')
  await noText(bodyOf(), 'FlareSolverr is reachable')
}, failApi('post', '/settings/flaresolverr/test', 502, 'Could not connect to http://192.168.1.10:8191.'))

const proxy = make(SourceProxyCard)
export const SourceProxyNotSetUp = proxy(async ({ canvas }) => {
  await canvas.findByRole('textbox', { name: 'URL' })
  await isDisabled(canvas, 'button', 'Test')
}, getJson('/settings/source-proxy', { url: null, sources: [] }))
export const SourceProxyTest = proxy(async ({ canvas, userEvent }) => {
  await testUrl(canvas, userEvent, 'http://192.168.1.20:3128')
  await seeText(bodyOf(), 'The proxy reached Weeb Central')
})
export const SourceProxyAllowsPrivate = proxy(async ({ canvas, userEvent }) => {
  await testUrl(canvas, userEvent, 'http://192.168.1.20:3128')
  await seeText(bodyOf(), /also connects to private addresses/)
}, postJson('/settings/source-proxy/test', { success: true, status: 200, allowsPrivate: true, flareSolverr: null }))
export const SourceProxySave = spyStory(SourceProxyCard, '/settings/source-proxy', async ({ canvas, userEvent }, spy) => {
  const url = await canvas.findByRole('textbox', { name: 'URL' })
  await waitFor(() => expect(url).toHaveValue('http://192.168.1.20:3128'))
  await userEvent.clear(url)
  await userEvent.type(url, 'http://10.0.0.9:8888')
  await clickBtn(canvas, userEvent, 'Save')
  await calledWith(spy, { url: 'http://10.0.0.9:8888', sources: ['weebcentral'] })
})

const client = make(DownloadClientCard)
export const DownloadClient = client(async ({ canvas }) => {
  await labelVal(canvas, 'Client', 'qBittorrent')
  await hasVal(canvas, 'textbox', 'Username', 'maki')
})
export const DownloadClientNotConfigured = client(({ canvas }) => labelVal(canvas, 'Client', ''), getClient())
export const DownloadClientDelugeHasNoUsername = client(async ({ canvas }) => {
  await labelVal(canvas, 'Client', 'Deluge')
  await noRole(canvas, 'textbox', 'Username')
}, getClient({ kind: 'deluge', url: 'http://192.168.1.20:8112' }))

const upgrades = make(UpgradeScanSection)
export const UpgradeScan = upgrades(async ({ canvas }) => {
  await isChecked(canvas, 'switch', /^Run the daily scan/)
  await seeRole(canvas, 'button', /^Default profile.*Balanced/)
})
export const UpgradeScanOff = upgrades(
  ({ canvas }) => isChecked(canvas, 'switch', /^Run the daily scan/, false),
  getUpgrades({ enabled: false, defaultProfileId: null }),
)
export const UpgradeScanNow = upgrades(async ({ canvas, userEvent }) => {
  await isEnabled(canvas, 'button', 'Scan now')
  await clickBtn(canvas, userEvent, 'Scan now')
})
export const UpgradeScanSkipReadChapters = spyStory(UpgradeScanSection, '/settings/upgrades', async ({ canvas, userEvent }, spy) => {
  await seeRole(canvas, 'button', /^Read chapters.*Scanned/)
  await openRow(canvas, userEvent, /^Read chapters/)
  await clickRole(canvas, userEvent, 'radio', /^Skipped/)
  await clickBtn(canvas, userEvent, /^Back/)
  await seeRole(canvas, 'button', /^Read chapters.*Skipped/)
  await clickBtn(canvas, userEvent, 'Save')
  await calledWith(spy, expect.objectContaining({ unreadOnly: true }))
})

const volumes = make(VolumeReleasesSection)
export const VolumeReleasesMissingSearchWithVolumeSearchOff = volumes(async ({ canvas }) => {
  await isChecked(canvas, 'switch', /^Search torrents for chapters no source has/)
  await isEnabled(canvas, 'switch', /^Search torrents for chapters no source has/)
  await isEnabled(canvas, 'button', /^Minimum seeders/)
  await isDisabled(canvas, 'button', /^Auto-grab size limit/)
}, getUpgrades({ volumeSearch: false }))
export const VolumeReleasesSearchOffLocksOpenPage = volumes(async ({ canvas, userEvent }) => {
  await openRow(canvas, userEvent, /^Search limits/)
  await isEnabled(canvas, 'textbox', 'Volume searches per run')
  await clickRole(canvas, userEvent, 'switch', /^Search torrents for volume releases/)
  await isDisabled(canvas, 'textbox', 'Volume searches per run')
})
export const VolumeReleasesSaveMinimumSeeders = spyStory(VolumeReleasesSection, '/settings/upgrades', async ({ canvas, userEvent }, spy) => {
  await openRow(canvas, userEvent, /^Minimum seeders/)
  const field = await canvas.findByRole('textbox', { name: 'Minimum seeders' })
  await waitFor(() => expect(field).toHaveValue('1'))
  await userEvent.clear(field)
  await userEvent.type(field, '5')
  await clickBtn(canvas, userEvent, /^Back/)
  await seeRole(canvas, 'button', /^Minimum seeders.*5/)
  await clickRole(canvas, userEvent, 'switch', /^Search torrents for chapters no source has/)
  await clickBtn(canvas, userEvent, 'Save')
  await calledWith(spy, expect.objectContaining({ torrentMinSeeders: 5, missingSearch: false }))
})

const indexer = make(IndexerSection)
export const Indexer = indexer(async ({ canvas }) => {
  await isChecked(canvas, 'checkbox', 'Nyaa Mirror')
  await isChecked(canvas, 'checkbox', 'Tokyo Archive (disabled in Prowlarr)', false)
  await isChecked(canvas, 'checkbox', 'Fakebay')
})
export const IndexerNotConfigured = indexer(async ({ canvas }) => {
  await labelVal(canvas, 'Indexer', 'Prowlarr', { selector: 'input' })
  await noRole(canvas, 'checkbox', 'Nyaa Mirror')
}, getJson('/settings/indexer', { ...d.indexerProwlarr, url: null, apiKey: null }))
export const IndexerListFailed = indexer(
  textPlay(/Could not load indexers from Prowlarr/),
  getFail('/settings/indexer/indexers', 502, 'Prowlarr refused the API key.'),
)
export const IndexerSwitchBackend = indexer(async ({ canvas, userEvent }) => {
  await userEvent.click(await canvas.findByLabelText('Indexer', { selector: 'input' }))
  await clickRole(bodyOf(), userEvent, 'option', 'Jackett')
  await seeText(canvas, /Save to switch to Jackett/)
}, http.get(api('/settings/indexer'), ({ request }) =>
  HttpResponse.json(new URL(request.url).searchParams.get('backend') === 'jackett' ? d.indexerJackett : d.indexerProwlarr),
))

export const DownloadClientRemovesAfterSeeding = client(async ({ canvas, userEvent }) => {
  await seeRole(canvas, 'button', /^Stalled torrents.*Given up after 1 hour/)
  await seeRole(canvas, 'button', /^Finished torrents.*removed after seeding/)
  await openRow(canvas, userEvent, /^Finished torrents/)
  await hasVal(canvas, 'textbox', 'Seed ratio', '2')
  await hasVal(canvas, 'textbox', 'Seeding time (minutes)', '4320')
  await isChecked(canvas, 'radio', 'After seeding')
}, ...afterSeeding())
export const DownloadClientRemovesRightAfterImport = client(async ({ canvas, userEvent }) => {
  await openRow(canvas, userEvent, /^Finished torrents/)
  await isChecked(canvas, 'radio', 'Right after import')
  await noRole(canvas, 'textbox', 'Seed ratio')
}, getDl({ removeCompleted: 'afterimport' }))
export const DownloadClientSeedTargetSaves = spyStory(DownloadClientCard, '/settings/downloadclient/lifecycle', async ({ canvas, userEvent }, spy) => {
  await openRow(canvas, userEvent, /^Finished torrents/)
  const ratio = await canvas.findByRole('textbox', { name: 'Seed ratio' })
  await waitFor(() => expect(ratio).toHaveValue('2'))
  await userEvent.clear(ratio)
  await userEvent.type(ratio, '1.5')
  await seeText(canvas, 'Unsaved')
  await clickBtn(canvas, userEvent, 'Save')
  await calledWith(spy, { stallHours: 1, seedRatio: 1.5, seedMinutes: 4320 })
}, ...afterSeeding())
export const DownloadClientWithoutSeedTargets = client(async ({ canvas, userEvent }) => {
  await seeRole(canvas, 'button', /^Stalled torrents.*Off/)
  await openRow(canvas, userEvent, /^Finished torrents/)
  await seeText(canvas, 'With no target, torrents stay in the client after import.')
  await clickBtn(canvas, userEvent, 'Read from qBittorrent')
  await seeText(bodyOf(), 'qBittorrent has no seed limits set, so there are no targets')
}, ...afterSeeding(
  getJson('/settings/downloadclient/lifecycle', { stallHours: 0, seedRatio: null, seedMinutes: null }),
  postJson('/settings/downloadclient/lifecycle/import', { seedRatio: null, seedMinutes: null, found: false }),
))
export const DownloadClientTransmissionHasNoSeedTime = client(async ({ canvas, userEvent }) => {
  await openRow(canvas, userEvent, /^Finished torrents/)
  await seeText(canvas, 'Transmission has no seeding time limit to read.')
  await seeRole(canvas, 'button', 'Read from Transmission')
}, ...afterSeeding(getClient({ kind: 'transmission', url: 'http://192.168.1.20:9091' })))
export const DownloadClientOpensDeclinedReleases = client(async ({ canvas, canvasElement, userEvent }) => {
  const modal = await openDialog(canvas, userEvent, 'Declined releases', 'Declined releases', canvasElement)
  await seeText(modal, 'Lanterns Over Kasumi v01-10 (2023) (Digital) (Paperlamp)')
})
