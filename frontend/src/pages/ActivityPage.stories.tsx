import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, getFail, getHang, getJson, getRoutes } from '../../.storybook/mocks/api'
import { awaitingImportItem, cutoffUnmetPage, downloadingItem, failedItems, longTitleItem, pausedAll, pausedSeriesAndDisk, pausedSources, proposals, queueItems, queuePage, upgradeHistoryPage, upgradeSettings, upgradesSummary } from '../../.storybook/mocks/operations/queue'
import { bodyOf, calledWith, clickBtn, clickRole, dialogOf, isDisabled, noRole, noText, phoneViewport, route, seeRole, seeText, textPlay } from '../../.storybook/storyHelpers'
import ActivityPage from './ActivityPage'

const meta = {
  component: ActivityPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...route('/activity', ['/activity']) },
} satisfies Meta<typeof ActivityPage>

export default meta
type Story = StoryObj<typeof meta>

const emptyPage = { items: [], total: 0, page: 1, pageSize: 25 }
const emptySummary = { active: 0, awaitingImport: 0, failed: 0 }
const emptyGroups = { entries: [], total: 0, itemTotal: 0, page: 1, pageSize: 25 }
const emptyQueueMsw = getRoutes({ '/queue': queuePage([]), '/queue/summary': emptySummary, '/queue/history/grouped': emptyGroups, '/queue/history': emptyPage })

const upgradesData = getRoutes({
  '/upgrades/summary': upgradesSummary,
  '/settings/upgrades': upgradeSettings,
  '/upgrades/proposals': proposals,
  '/upgrades/history': upgradeHistoryPage(),
  '/upgrades/cutoff-unmet': cutoffUnmetPage(),
})
const upgradesTab = route('/activity', ['/activity?tab=upgrades'])
const upgradesWithSummary = (summaryHandler: (typeof upgradesData)[number]) => ({ ...upgradesTab, msw: [summaryHandler, ...upgradesData.slice(1)] })
const emptyUpgradesParams = (summaryPatch: object) => ({
  ...upgradesTab,
  msw: getRoutes({
    '/upgrades/summary': { ...upgradesSummary, lastScanDate: null, lastVolumeSearchDate: null, trashBytes: 0, trashFiles: 0, ...summaryPatch },
    '/upgrades/proposals': [],
    '/upgrades/history': upgradeHistoryPage([]),
    '/upgrades/cutoff-unmet': { rows: [], total: 0, page: 1, pageSize: 25 },
    '/settings/upgrades': upgradeSettings,
  }),
})

export const Default: Story = {
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByText('Lanterns Over Kasumi').length).toBeGreaterThan(0))
    await waitFor(() => expect(canvas.getAllByText('Needs review').length).toBeGreaterThan(0))
    await seeText(canvas, 'The source returned no pages', 'History')
  },
}

export const StripNeverUndercountsTheRows: Story = {
  parameters: { msw: [getJson('/queue/summary', emptySummary)] },
  play: async ({ canvasElement }) => {
    const figure = (label: string) =>
      [...canvasElement.querySelectorAll('.figure-strip-item')].find((c) => c.querySelector('.figure-strip-l')?.textContent === label)?.querySelector('.figure-strip-n')?.textContent
    await waitFor(() => expect(figure('Failed')).toBe(String(queueItems.filter((q) => q.status === 'Failed').length)))
    await expect(figure('Needs review')).toBe(String(queueItems.filter((q) => q.status === 'AwaitingImport').length))
  },
}

export const EmptyQueue: Story = { parameters: { msw: emptyQueueMsw }, play: textPlay('Nothing in the queue', 'No history yet') }
export const Loading: Story = { parameters: { msw: [getHang('/queue'), getHang('/queue/history/grouped')] } }
export const SourcesPaused: Story = { parameters: { msw: [getJson('/queue/pause', pausedSources)] }, play: textPlay('Asura Scans paused') }
export const TimeLeft: Story = { play: textPlay('Time left', 'About 10m left') }
export const TruncatedList: Story = { parameters: { msw: [getJson('/queue', queuePage(queueItems, 1450))] }, play: textPlay(/Showing \d+ of 1450 queued items/) }
export const LongTitles: Story = { parameters: { msw: [getJson('/queue', queuePage([longTitleItem, ...queueItems.slice(0, 4)]))] }, play: textPlay(/The Unabridged Account of the Lamp Keepers/) }
export const HistoryFailed: Story = { parameters: { msw: [getFail('/queue/history/grouped', 500, 'The history could not be read')] }, play: textPlay('The history could not be read') }

export const StatsStripHiddenAtZero: Story = {
  parameters: { msw: emptyQueueMsw },
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByText('Nothing in the queue')
    const strip = canvasElement.querySelector('.figure-strip-reveal')
    await expect(strip).toHaveAttribute('data-hidden')
    await expect(strip).toHaveAttribute('inert')
  },
}

export const StatsStripShownWithValue: Story = {
  parameters: { msw: getRoutes({ '/queue': queuePage([failedItems[0]]), '/queue/history/grouped': emptyGroups, '/queue/history': emptyPage }) },
  play: async ({ canvasElement }) => {
    const strip = await waitFor(() => { const f = canvasElement.querySelector('.figure-strip-reveal'); expect(f).not.toBeNull(); return f! })
    await expect(strip).not.toHaveAttribute('data-hidden')
    await expect(within(strip as HTMLElement).getByText('Failed')).toBeVisible()
  },
}

export const QueueLoadFailed: Story = {
  parameters: { msw: [getFail('/queue', 500, 'The queue could not be read'), getFail('/queue/history/grouped', 500, 'The history could not be read')] },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByText("Couldn't load this section").length).toBeGreaterThan(0))
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Retry' }).length).toBeGreaterThan(0))
  },
}

export const AllDownloadsPaused: Story = {
  parameters: { msw: [getJson('/queue/pause', pausedAll)] },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Downloads paused')
    await waitFor(() => expect(canvas.getAllByText('Paused').length).toBeGreaterThan(0))
  },
}

export const SeriesPausedAndDiskLow: Story = {
  parameters: { msw: [getJson('/queue/pause', pausedSeriesAndDisk)] },
  play: async ({ canvas }) => {
    await seeText(canvas, /^Downloads for .+ paused$/, /Downloads into \/mnt\/ssd\/manga wait for disk space/)
    await waitFor(() => expect(canvas.getAllByText('Waiting for disk space').length).toBeGreaterThan(0))
    await waitFor(() => expect(canvas.getAllByRole('button', { name: /^Resume downloads for / }).length).toBeGreaterThan(0))
  },
}

export const TimeLeftLinesUpWithTheTitle: Story = {
  play: async ({ canvas }) => {
    const eta = (await canvas.findAllByText(/^About .+ left$/, { selector: 'td .queue-eta' }))[0]
    const title = (eta.closest('td') as HTMLElement).querySelector('.series-cell-text') as HTMLElement
    const text = eta.ownerDocument.createRange()
    text.selectNodeContents(eta)
    await expect(Math.abs(text.getBoundingClientRect().left - title.getBoundingClientRect().left)).toBeLessThanOrEqual(2)
  },
}

export const UpgradeBadgeOnPhone: Story = {
  ...phoneViewport,
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByText('Upgrade').some((b) => b.checkVisibility())).toBe(true))
    await expect(canvas.getAllByText('Replace').some((b) => b.checkVisibility())).toBe(true)
  },
}

export const TimeLeftHiddenWithoutHistory: Story = {
  parameters: { msw: [getJson('/queue/eta', { queueSeconds: null, series: [], held: false })] },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByText('Lanterns Over Kasumi').length).toBeGreaterThan(0))
    await expect(canvas.queryByText('Time left')).not.toBeInTheDocument()
  },
}

export const HistoryUpgradeOldCopyGone: Story = {
  parameters: {
    msw: [
      getJson('/queue/history/grouped', () => {
        const base = queueItems.find((q) => q.upgrade?.outcome === 'rejected')!
        return { entries: [{ items: [{ ...base, upgrade: { ...base.upgrade!, outcome: 'applied', reason: null, historyId: 77, trashAvailable: false } }] }], total: 1, itemTotal: 1, page: 1, pageSize: 25 }
      }),
    ],
  },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Old copy gone')
    await expect(canvas.queryByRole('button', { name: 'Revert this upgrade' })).not.toBeInTheDocument()
  },
}

export const ReaderView: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByText('Lanterns Over Kasumi').length).toBeGreaterThan(0))
    for (const name of ['Pause downloads', 'More queue actions', 'Review']) await expect(canvas.queryByRole('button', { name })).not.toBeInTheDocument()
  },
}

export const ClearQueueConfirm: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'More queue actions')
    const body = bodyOf(canvasElement)
    await clickRole(body, userEvent, 'menuitem', 'Clear queue')
    const dialog = await dialogOf(undefined, canvasElement)
    await waitFor(() => expect(dialog.getByText(/Pending downloads will be removed/)).toBeVisible())
    await clickBtn(dialog, userEvent, 'Cancel')
    await waitFor(() => expect(body.queryByRole('dialog')).not.toBeInTheDocument())
  },
}

export const RemoveTorrentRelease: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const row = (await canvas.findByText(awaitingImportItem.releaseTitle!)).closest('tr')!
    await clickBtn(within(row), userEvent, /^Remove .* from the queue$/)
    const dialog = await dialogOf(undefined, canvasElement)
    await waitFor(() => expect(dialog.getByRole('checkbox', { name: "Don't grab this release again" })).toBeChecked())
  },
}

const restored = fn()
export const RemoveOneDownloadUndo: Story = {
  parameters: { msw: [http.post(api('/queue/:id/restore'), ({ params }) => { restored(Number(params.id)); return new HttpResponse(null, { status: 204 }) })] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    restored.mockClear()
    await clickBtn(canvas, userEvent, /^Remove .*\b143 from the queue$/)
    const body = bodyOf(canvasElement)
    await noRole(body, 'dialog')
    await seeText(body, /^Removed .*\b143 from the queue\.$/)
    await clickBtn(body, userEvent, 'Undo')
    await calledWith(restored, downloadingItem.id)
  },
}

export const ReviewParkedDownload: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[0])
    const dialog = await dialogOf('Review import', canvasElement)
    await waitFor(async () => expect(await dialog.findByRole('checkbox', { name: 'Import Clockwork Tea House v01.cbz' })).toBeVisible())
  },
}

export const HistoryPaging: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findAllByText('Lanterns Over Kasumi')
    await clickBtn(canvas, userEvent, '2')
    await waitFor(() => expect(canvas.queryByRole('button', { name: '3' })).not.toBeInTheDocument())
  },
}

export const HistoryGroupedRun: Story = {
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, '10 chapters')
    await clickBtn(canvas, userEvent, /^Chapters of /)
    await seeText(canvas, 'Vol. 3')
    await waitFor(() => expect(document.querySelectorAll('.history-chip').length).toBe(10))
    await waitFor(() => expect(document.querySelectorAll('.history-chip-alt').length).toBe(1))
  },
}

export const HistoryUngrouped: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('10 chapters')
    await clickRole(canvas, userEvent, 'switch', 'Group chapters')
    await waitFor(() => expect(canvas.queryByText('10 chapters')).toBeNull())
    await waitFor(() => expect(localStorage.getItem('maki.activity.historyGrouped')).toBe('off'))
  },
}

export const HistoryFilteredEmpty: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('10 chapters')
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Filter by series' }), 'zzz')
    await seeText(canvas, 'Nothing matches these filters')
    await clickBtn(canvas, userEvent, 'Clear filters')
    await seeText(canvas, '10 chapters')
  },
}

export const UpgradesTab: Story = {
  parameters: { ...upgradesTab, msw: upgradesData },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Recent upgrades', 'Volume releases waiting for you', 'Cutoff unmet', 'Old copy gone')
    await seeRole(canvas, 'button', 'Scan now')
  },
}

export const UpcomingTab: Story = {
  parameters: route('/activity', ['/activity?tab=upcoming']),
  play: async ({ canvas }) => {
    await seeText(canvas, 'Running late')
    await expect(await canvas.findByRole('tab', { name: 'Upcoming', selected: true })).toBeVisible()
  },
}

export const SwitchToUpcoming: Story = {
  play: async ({ canvas, userEvent }) => { await clickRole(canvas, userEvent, 'tab', 'Upcoming'); await seeText(canvas, 'Further out') },
}

export const SwitchToUpgrades: Story = {
  parameters: { msw: upgradesData },
  play: async ({ canvas, userEvent }) => { await clickRole(canvas, userEvent, 'tab', /Upgrades/); await seeText(canvas, 'Recent upgrades') },
}

export const UpgradesScanRunning: Story = {
  parameters: upgradesWithSummary(getJson('/upgrades/summary', { ...upgradesSummary, scanRunning: true })),
  play: async ({ canvas }) => { await isDisabled(canvas, 'button', 'Scan running…') },
}

export const UpgradesNothingYet: Story = {
  parameters: emptyUpgradesParams({}),
  play: async ({ canvas }) => { await seeText(canvas, 'Every file meets its cutoff'); await noText(canvas, 'Recent upgrades') },
}

export const UpgradesFreshInstance: Story = {
  parameters: emptyUpgradesParams({ profilesConfigured: false }),
  play: async ({ canvas }) => {
    await seeText(canvas, 'Upgrades are not set up yet')
    await seeRole(canvas, 'link', 'Set up quality profiles')
    await noText(canvas, 'Cutoff unmet')
  },
}

export const UpgradesNoProfile: Story = {
  parameters: upgradesWithSummary(getJson('/upgrades/summary', { ...upgradesSummary, profilesConfigured: false })),
  play: textPlay('No quality profile assigned yet'),
}
export const UpgradesLoading: Story = { parameters: upgradesWithSummary(getHang('/upgrades/summary')) }
export const UpgradesLoadFailed: Story = {
  parameters: upgradesWithSummary(getFail('/upgrades/summary', 500, 'The upgrade summary failed')),
  play: textPlay('The upgrade summary failed'),
}

export const UpgradesReaderView: Story = {
  parameters: { ...upgradesTab, auth: 'reader', msw: upgradesData },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Recent upgrades')
    await expect(canvas.queryByRole('button', { name: 'Scan now' })).not.toBeInTheDocument()
  },
}
