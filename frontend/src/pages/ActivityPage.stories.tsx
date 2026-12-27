import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import {
  awaitingImportItem,
  downloadingItem,
  cutoffUnmetPage,
  failedItems,
  longTitleItem,
  pausedAll,
  pausedSeriesAndDisk,
  pausedSources,
  proposals,
  queueItems,
  queuePage,
  upgradeHistoryPage,
  upgradeSettings,
  upgradesSummary,
  volumeInPlaceItem,
} from '../../.storybook/mocks/operations/queue'
import {
  failedCause,
  needsYouWith,
  otherKinds,
  removeFailed,
  retryFailed,
  waitingCause,
} from '../../.storybook/mocks/operations/needsYou'
import ActivityPage from './ActivityPage'

const meta = {
  component: ActivityPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', router: { path: '/activity', initialEntries: ['/activity'] } },
} satisfies Meta<typeof ActivityPage>

export default meta
type Story = StoryObj<typeof meta>

const emptyPage = { items: [], total: 0, page: 1, pageSize: 25 }
const emptySummary = { active: 0, awaitingImport: 0, failed: 0 }
const emptyGroups = { entries: [], total: 0, itemTotal: 0, page: 1, pageSize: 25 }

/** The upgrades endpoints, pinned here so the tab's content does not depend on another area's mocks. */
const upgradesData = [
  http.get(api('/upgrades/summary'), () => HttpResponse.json(upgradesSummary)),
  http.get(api('/settings/upgrades'), () => HttpResponse.json(upgradeSettings)),
  http.get(api('/upgrades/proposals'), () => HttpResponse.json(proposals)),
  http.get(api('/upgrades/history'), () => HttpResponse.json(upgradeHistoryPage())),
  http.get(api('/upgrades/cutoff-unmet'), () => HttpResponse.json(cutoffUnmetPage())),
]
const upgradesTab = { router: { path: '/activity', initialEntries: ['/activity?tab=upgrades'] } }

export const Default: Story = {
  play: async ({ canvas }) => {
    await waitFor(() => expect((canvas.getAllByText('Lanterns Over Kasumi')).length).toBeGreaterThan(0))
    await waitFor(() => expect(canvas.getAllByText('Needs review').length).toBeGreaterThan(0))
    await expect(await canvas.findByText('The source returned no pages')).toBeVisible()
    await expect(await canvas.findByText('History')).toBeVisible()
  },
}

/** The summary polls apart from the list; a stale one never makes the strip say fewer than the rows. */
export const StripNeverUndercountsTheRows: Story = {
  parameters: {
    msw: [http.get(api('/queue/summary'), () => HttpResponse.json({ active: 0, awaitingImport: 0, failed: 0 }))],
  },
  play: async ({ canvasElement }) => {
    const figure = (label: string) =>
      [...canvasElement.querySelectorAll('.figure-strip-item')].find((cell) => cell.querySelector('.figure-strip-l')?.textContent === label)
        ?.querySelector('.figure-strip-n')?.textContent
    const failed = String(queueItems.filter((q) => q.status === 'Failed').length)
    const review = String(queueItems.filter((q) => q.status === 'AwaitingImport').length)
    await waitFor(() => expect(figure('Failed')).toBe(failed))
    await expect(figure('Needs review')).toBe(review)
  },
}

export const EmptyQueue: Story = {
  parameters: {
    msw: [
      http.get(api('/queue'), () => HttpResponse.json(queuePage([]))),
      http.get(api('/queue/summary'), () => HttpResponse.json(emptySummary)),
      http.get(api('/queue/history/grouped'), () => HttpResponse.json(emptyGroups)),
      http.get(api('/queue/history'), () => HttpResponse.json(emptyPage)),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Nothing in the queue')).toBeVisible()
    await expect(await canvas.findByText('No history yet')).toBeVisible()
  },
}

const sentFailed = fn()
const failuresByCause = [
  failedCause('needsPurchase', 'error.download.sourceNeedsPurchase', 'comick', [
    removeFailed('error.download.sourceNeedsPurchase', 'comick'),
    retryFailed('error.download.sourceNeedsPurchase', 'comick'),
  ]),
  failedCause('notDelivered', 'error.download.noPages', 'mangadex', [retryFailed('error.download.noPages', 'mangadex')], { count: 4 }),
  waitingCause('weebcentral', 25),
]

/** Failures by cause above the queue. Remove asks with the number it counted, and Cancel sends nothing. */
export const FailuresByCause: Story = {
  beforeEach: () => {
    sentFailed.mockClear()
  },
  parameters: {
    msw: [
      ...needsYouWith(failuresByCause),
      http.get(api('/queue/failed'), () =>
        HttpResponse.json([
          { reasonKey: 'error.download.sourceNeedsPurchase', sourceName: 'comick', count: 12 },
          { reasonKey: 'error.download.noPages', sourceName: 'mangadex', count: 4 },
        ]),
      ),
      http.post(api('/queue/remove-failed'), () => {
        sentFailed()
        return HttpResponse.json({ affected: 12 })
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('heading', { name: 'Needs you' })).toBeVisible()
    await expect(canvas.getByText(/wants these chapters bought$/)).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Remove from queue' }))
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: /Remove 12 failed downloads\?/ })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(body.queryByRole('dialog', { name: /Remove 12 failed downloads\?/ })).toBeNull())
    await expect(sentFailed).not.toHaveBeenCalled()
  },
}

/** The group says that the disk is full, so the banner under it doesn't. A pause stays the banner's own. */
export const FullDiskIsSaidOnce: Story = {
  parameters: {
    msw: [
      ...needsYouWith(otherKinds),
      http.get(api('/queue/pause'), () => HttpResponse.json(pausedSeriesAndDisk)),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/has no room for more downloads$/)).toBeVisible()
    await waitFor(() => expect(canvas.queryByText(/wait for disk space/)).toBeNull())
    await expect(canvas.queryByText('Downloads are paused')).toBeNull()
  },
}

/** `/activity#queue` goes to the rows, also when what stands above them comes later. */
export const ArrivesAtTheQueue: Story = {
  parameters: {
    router: { path: '/activity', initialEntries: ['/activity#queue'] },
    msw: [
      http.get(api('/needs-you'), async () => {
        await delay(400)
      }),
      ...needsYouWith(failuresByCause),
    ],
  },
  play: async ({ canvasElement }) => {
    const table = () => canvasElement.querySelector('.activity-queue-table')
    await waitFor(() => expect(table()).not.toBeNull())
    await waitFor(() => expect(canvasElement.ownerDocument.activeElement?.contains(table())).toBe(true))
    await new Promise((resolve) => setTimeout(resolve, 900))
    await expect(table()!.getBoundingClientRect().top).toBeLessThan(window.innerHeight / 2)
    await expect(table()!.getBoundingClientRect().top).toBeGreaterThanOrEqual(0)
  },
}

/** On a phone a row is two lines, with its buttons behind one menu. */
export const QueueOnAPhone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await waitFor(() => expect(canvasElement.querySelectorAll('.activity-queue-table tbody tr').length).toBeGreaterThan(0))
    const table = canvasElement.querySelector('.activity-queue-table')!
    await waitFor(() => expect(table.scrollWidth).toBeLessThanOrEqual(table.parentElement!.clientWidth))
    await userEvent.click(canvas.getAllByRole('button', { name: /^More actions for / })[0])
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('menuitem', { name: 'Remove' })).toBeVisible()
  },
}

/** Nothing to count, so the figure strip stays out of the page. */
export const StatsStripHiddenAtZero: Story = {
  parameters: {
    msw: [
      http.get(api('/queue'), () => HttpResponse.json(queuePage([]))),
      http.get(api('/queue/summary'), () => HttpResponse.json(emptySummary)),
      http.get(api('/queue/history/grouped'), () => HttpResponse.json(emptyGroups)),
      http.get(api('/queue/history'), () => HttpResponse.json(emptyPage)),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByText('Nothing in the queue')
    const strip = canvasElement.querySelector('.figure-strip-reveal')
    await expect(strip).toHaveAttribute('data-hidden')
    await expect(strip).toHaveAttribute('inert')
  },
}

/** One count above zero brings the strip back. */
export const StatsStripShownWithValue: Story = {
  parameters: {
    msw: [
      http.get(api('/queue'), () => HttpResponse.json(queuePage([failedItems[0]]))),
      http.get(api('/queue/history/grouped'), () => HttpResponse.json(emptyGroups)),
      http.get(api('/queue/history'), () => HttpResponse.json(emptyPage)),
    ],
  },
  play: async ({ canvasElement }) => {
    const strip = await waitFor(() => {
      const found = canvasElement.querySelector('.figure-strip-reveal:not([data-hidden])')
      expect(found).not.toBeNull()
      return found!
    })
    await expect(strip).not.toHaveAttribute('data-hidden')
    await waitFor(() => expect(within(strip as HTMLElement).getByText('Failed')).toBeVisible())
  },
}

export const Loading: Story = {
  parameters: {
    msw: [
      http.get(api('/queue'), () => neverResolve()),
      http.get(api('/queue/history/grouped'), () => neverResolve()),
    ],
  },
}

export const QueueLoadFailed: Story = {
  parameters: {
    msw: [
      http.get(api('/queue'), () => failWith(500, 'The queue could not be read')),
      http.get(api('/queue/history/grouped'), () => failWith(500, 'The history could not be read')),
    ],
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect((canvas.getAllByText("Couldn't load this section")).length).toBeGreaterThan(0))
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Retry' }).length).toBeGreaterThan(0))
  },
}

export const AllDownloadsPaused: Story = {
  parameters: { msw: [http.get(api('/queue/pause'), () => HttpResponse.json(pausedAll))] },
  play: async ({ canvas }) => {
    // The page bar says it too, once the header has scrolled away.
    await expect(await canvas.findByText('Downloads paused', { ignore: '[inert] *' })).toBeVisible()
    await waitFor(() => expect((canvas.getAllByText('Paused')).length).toBeGreaterThan(0))
  },
}

export const SourcesPaused: Story = {
  parameters: { msw: [http.get(api('/queue/pause'), () => HttpResponse.json(pausedSources))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Asura Scans paused')).toBeVisible()
  },
}

export const SeriesPausedAndDiskLow: Story = {
  parameters: { msw: [http.get(api('/queue/pause'), () => HttpResponse.json(pausedSeriesAndDisk))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/^Downloads for .+ paused$/)).toBeVisible()
    await expect(await canvas.findByText(/Downloads into \/mnt\/ssd\/manga wait for disk space/)).toBeVisible()
    await waitFor(() => expect(canvas.getAllByText('Waiting for disk space').length).toBeGreaterThan(0))
    await waitFor(() => expect(canvas.getAllByRole('button', { name: /^Resume downloads for / }).length).toBeGreaterThan(0))
  },
}

export const TimeLeft: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Time left')).toBeVisible()
    await expect(await canvas.findByText('About 10m left')).toBeVisible()
  },
}

/** A row's time left shares the line under the title with the chapter, so it never makes the row taller. */
export const TimeLeftSharesTheChapterLine: Story = {
  play: async ({ canvas }) => {
    const eta = (await canvas.findAllByText(/^About .+ left$/, { selector: 'td .series-line-keep' }))[0]
    const facts = eta.closest('.series-line-facts') as HTMLElement
    const chapter = facts.querySelector('.series-line-meta') as HTMLElement
    await expect(eta.getBoundingClientRect().left).toBeGreaterThan(chapter.getBoundingClientRect().left)
    await expect(Math.abs(eta.getBoundingClientRect().bottom - facts.getBoundingClientRect().bottom)).toBeLessThanOrEqual(2)
  },
}

/** On a phone the source column is hidden, and an upgrade keeps its badge under the status. */
export const UpgradeBadgeOnPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByText('Upgrade').some((badge) => badge.checkVisibility())).toBe(true))
    await expect(canvas.getAllByText('Replace').some((badge) => badge.checkVisibility())).toBe(true)
  },
}

export const TimeLeftHiddenWithoutHistory: Story = {
  parameters: {
    msw: [http.get(api('/queue/eta'), () => HttpResponse.json({ queueSeconds: null, series: [], held: false }))],
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByText('Lanterns Over Kasumi').length).toBeGreaterThan(0))
    await expect(canvas.queryByText('Time left')).not.toBeInTheDocument()
  },
}

export const TruncatedList: Story = {
  parameters: {
    msw: [http.get(api('/queue'), () => HttpResponse.json(queuePage(queueItems, 1450)))],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Showing \d+ of 1450 queued items/)).toBeVisible()
  },
}

export const LongTitles: Story = {
  parameters: {
    msw: [http.get(api('/queue'), () => HttpResponse.json(queuePage([longTitleItem, ...queueItems.slice(0, 4)])))],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/The Unabridged Account of the Lamp Keepers/)).toBeVisible()
  },
}

/** An applied upgrade in History whose trashed copy is gone says so in its row, not in a tooltip on a disabled button. */
export const HistoryUpgradeOldCopyGone: Story = {
  parameters: {
    msw: [
      http.get(api('/queue/history/grouped'), () => {
        const base = queueItems.find((q) => q.upgrade?.outcome === 'rejected')!
        const gone: typeof base = {
          ...base,
          upgrade: { ...base.upgrade!, outcome: 'applied', reason: null, historyId: 77, trashAvailable: false },
        }
        return HttpResponse.json({ entries: [{ items: [gone] }], total: 1, itemTotal: 1, page: 1, pageSize: 25 })
      }),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Old copy gone')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Revert this upgrade' })).not.toBeInTheDocument()
  },
}

export const ReaderView: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await waitFor(() => expect((canvas.getAllByText('Lanterns Over Kasumi')).length).toBeGreaterThan(0))
    await expect(canvas.queryByRole('button', { name: 'Pause downloads' })).not.toBeInTheDocument()
    await expect(canvas.queryByRole('button', { name: 'More queue actions' })).not.toBeInTheDocument()
    await expect(canvas.queryByRole('button', { name: 'Review' })).not.toBeInTheDocument()
  },
}

export const ClearQueueConfirm: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More queue actions' }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Clear queue' }))
    const dialog = await body.findByRole('dialog')
    await waitFor(() => expect(within(dialog).getByText(/^\d+ waiting downloads?$/)).toBeVisible())
    await expect(within(dialog).getByText('Everything already downloaded')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(body.queryByRole('dialog')).not.toBeInTheDocument())
  },
}

export const RemoveTorrentRelease: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const row = (await canvas.findByText(awaitingImportItem.releaseTitle!)).closest('tr')!
    await userEvent.click(await within(row).findByRole('button', { name: /^Remove .* from the queue$/ }))
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog')
    await waitFor(() => expect(within(dialog).getByRole('checkbox', { name: "Don't grab this release again" })).toBeChecked())
  },
}

/** A volume taken in place of chapters says so, and removing it warns that nothing queues them again. */
export const RemoveVolumeInPlaceOfChapters: Story = {
  parameters: {
    msw: [http.get(api('/queue'), () => HttpResponse.json(queuePage([volumeInPlaceItem, ...queueItems])))],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const row = (await canvas.findByText('In place of 5 chapters')).closest('tr')!
    await expect(within(row).getByText('37%')).toBeVisible()
    await userEvent.click(await within(row).findByRole('button', { name: /^Remove .* from the queue$/ }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await waitFor(() => expect(within(dialog).getByText(/^The 5 chapters it was taken in place of stay wanted/)).toBeVisible())
  },
}

const restored = fn()

/** One chapter row goes on one click, and the toast's Undo asks the server to put it back. */
export const RemoveOneDownloadUndo: Story = {
  parameters: {
    msw: [
      http.post(api('/queue/:id/restore'), ({ params }) => {
        restored(Number(params.id))
        return new HttpResponse(null, { status: 204 })
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    restored.mockClear()
    await userEvent.click(await canvas.findByRole('button', { name: /^Remove .*\b143 from the queue$/ }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(body.queryByRole('dialog')).toBeNull()
    await expect(await body.findByText('Removed from the queue')).toBeVisible()
    await userEvent.click(await body.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(restored).toHaveBeenCalledWith(downloadingItem.id))
  },
}

export const ReviewParkedDownload: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[0])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review import' })
    await waitFor(async () => expect(await within(dialog).findByRole('checkbox', { name: 'Import Clockwork Tea House v01.cbz' })).toBeVisible())
  },
}

export const HistoryPaging: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findAllByText('Lanterns Over Kasumi')
    await userEvent.click(await canvas.findByRole('button', { name: '2' }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: '3' })).not.toBeInTheDocument())
  },
}

/** A series' burst is one row; opened, its chapters show as chips, the odd source dashed. */
export const HistoryGroupedRun: Story = {
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('10 chapters')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: /^Chapters of / }))
    await expect(await canvas.findByText('Vol. 3')).toBeVisible()
    await waitFor(() => expect(document.querySelectorAll('.history-chip').length).toBe(10))
    await waitFor(() => expect(document.querySelectorAll('.history-chip-alt').length).toBe(1))
  },
}

/** Switching grouping off lists every chapter on its own row again, and the choice is remembered. */
export const HistoryUngrouped: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('10 chapters')
    await userEvent.click(await canvas.findByRole('button', { name: 'Grouped' }))
    await waitFor(() => expect(canvas.queryByText('10 chapters')).toBeNull())
    await waitFor(() => expect(localStorage.getItem('maki.activity.historyGrouped')).toBe('off'))
  },
}

/** A filter that matches nothing says so and offers the way back. */
export const HistoryFilteredEmpty: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('10 chapters')
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Search series' }), 'zzz')
    await expect(await canvas.findByText('Nothing matches these filters')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Clear filters' }))
    await expect(await canvas.findByText('10 chapters')).toBeVisible()
  },
}

export const HistoryFailed: Story = {
  parameters: { msw: [http.get(api('/queue/history/grouped'), () => failWith(500, 'The history could not be read'))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The history could not be read')).toBeVisible()
  },
}

export const UpgradesTab: Story = {
  parameters: { ...upgradesTab, msw: upgradesData },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Recent upgrades')).toBeVisible()
    await expect(await canvas.findByText('Volume releases waiting for you')).toBeVisible()
    await expect(await canvas.findByText('Cutoff unmet')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Scan now' })).toBeVisible()
    // An upgrade whose trashed copy is gone says so in the row, not in a tooltip on a disabled button.
    await expect(await canvas.findByText('Old copy gone')).toBeVisible()
  },
}

export const UpcomingTab: Story = {
  parameters: { router: { path: '/activity', initialEntries: ['/activity?tab=upcoming'] } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Running late')).toBeVisible()
    await expect(await canvas.findByRole('tab', { name: 'Upcoming', selected: true })).toBeVisible()
  },
}

export const SwitchToUpcoming: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('tab', { name: 'Upcoming' }))
    await expect(await canvas.findByText('Further out')).toBeVisible()
  },
}

export const SwitchToUpgrades: Story = {
  parameters: { msw: upgradesData },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('tab', { name: /Upgrades/ }))
    await expect(await canvas.findByText('Recent upgrades')).toBeVisible()
  },
}

export const UpgradesScanRunning: Story = {
  parameters: {
    ...upgradesTab,
    msw: [
      http.get(api('/upgrades/summary'), () => HttpResponse.json({ ...upgradesSummary, scanRunning: true })),
      ...upgradesData.slice(1),
    ],
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Scan running…' })).toBeDisabled())
  },
}

export const UpgradesNothingYet: Story = {
  parameters: {
    ...upgradesTab,
    msw: [
      http.get(api('/upgrades/summary'), () =>
        HttpResponse.json({ ...upgradesSummary, lastScanDate: null, lastVolumeSearchDate: null, trashBytes: 0, trashFiles: 0 }),
      ),
      http.get(api('/upgrades/proposals'), () => HttpResponse.json([])),
      http.get(api('/upgrades/history'), () => HttpResponse.json(upgradeHistoryPage([]))),
      http.get(api('/upgrades/cutoff-unmet'), () =>
        HttpResponse.json({ rows: [], total: 0, page: 1, pageSize: 25 }),
      ),
      http.get(api('/settings/upgrades'), () => HttpResponse.json(upgradeSettings)),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Every file meets its cutoff')).toBeVisible()
    await expect(canvas.queryByText('Recent upgrades')).toBeNull()
  },
}

/** A fresh instance: never scanned, no quality profile, nothing upgraded. */
export const UpgradesFreshInstance: Story = {
  parameters: {
    ...upgradesTab,
    msw: [
      http.get(api('/upgrades/summary'), () =>
        HttpResponse.json({
          ...upgradesSummary,
          profilesConfigured: false,
          lastScanDate: null,
          lastVolumeSearchDate: null,
          trashBytes: 0,
          trashFiles: 0,
        }),
      ),
      http.get(api('/upgrades/proposals'), () => HttpResponse.json([])),
      http.get(api('/upgrades/history'), () => HttpResponse.json(upgradeHistoryPage([]))),
      http.get(api('/upgrades/cutoff-unmet'), () =>
        HttpResponse.json({ rows: [], total: 0, page: 1, pageSize: 25 }),
      ),
      http.get(api('/settings/upgrades'), () => HttpResponse.json(upgradeSettings)),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Upgrades are not set up yet')).toBeVisible()
    await expect(await canvas.findByRole('link', { name: 'Set up quality profiles' })).toBeVisible()
    await expect(canvas.queryByText('Cutoff unmet')).toBeNull()
  },
}

export const UpgradesNoProfile: Story = {
  parameters: {
    ...upgradesTab,
    msw: [
      http.get(api('/upgrades/summary'), () => HttpResponse.json({ ...upgradesSummary, profilesConfigured: false })),
      ...upgradesData.slice(1),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No quality profile assigned yet')).toBeVisible()
  },
}

export const UpgradesLoading: Story = {
  parameters: { ...upgradesTab, msw: [http.get(api('/upgrades/summary'), () => neverResolve()), ...upgradesData.slice(1)] },
}

export const UpgradesLoadFailed: Story = {
  parameters: {
    ...upgradesTab,
    msw: [http.get(api('/upgrades/summary'), () => failWith(500, 'The upgrade summary failed')), ...upgradesData.slice(1)],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The upgrade summary failed')).toBeVisible()
  },
}

export const UpgradesReaderView: Story = {
  parameters: { ...upgradesTab, auth: 'reader', msw: upgradesData },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Recent upgrades')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Scan now' })).not.toBeInTheDocument()
  },
}
