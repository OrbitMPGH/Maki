import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import {
  awaitingImportItem,
  downloadingItem,
  cutoffUnmetPage,
  failedItems,
  idleQueue,
  longTitleItem,
  pausedAll,
  pausedSeriesAndDisk,
  pausedSources,
  proposals,
  queueItems,
  queueOf,
  rateLimitedItem,
  upgradeHistoryPage,
  upgradeSettings,
  upgradesSummary,
  volumeInPlaceItem,
  waitingSeries,
} from '../../../.storybook/mocks/operations/queue'
import {
  failedCause,
  needsYouWith,
  otherKinds,
  removeFailed,
  retryFailed,
  waitingCause,
} from '../../../.storybook/mocks/operations/needsYou'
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

/** What the queue's figures say, by their label. */
const figure = (canvasElement: HTMLElement, label: string) =>
  [...canvasElement.querySelectorAll('.figure-strip-item')]
    .find((cell) => cell.querySelector('.figure-strip-l')?.textContent === label)
    ?.querySelector('.figure-strip-n')?.textContent

const row = (canvasElement: HTMLElement, name: string) =>
  [...canvasElement.querySelectorAll<HTMLElement>('.queue-row')].find((el) => el.querySelector('.series-title')?.textContent === name)!

const emptyQueue = [
  ...queueOf([], { queueSeconds: null }),
  http.get(api('/queue/summary'), () => HttpResponse.json(emptySummary)),
  http.get(api('/needs-you'), () => HttpResponse.json([])),
]

export const Default: Story = {
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('heading', { name: 'Downloading now' })).toBeVisible()
    await expect(await canvas.findByText('14 of 22 pages')).toBeVisible()
    await expect(await canvas.findByRole('heading', { name: 'Up next' })).toBeVisible()
    await expect(await canvas.findByRole('heading', { name: 'Just finished' })).toBeVisible()
    const history = await canvas.findByRole('heading', { name: 'History' })
    await expect(history.compareDocumentPosition(canvas.getByRole('heading', { name: 'Up next' })) & Node.DOCUMENT_POSITION_PRECEDING).toBeTruthy()
    // A series that downloads and has more waiting stands first.
    const first = canvasElement.querySelector('.queue-row .series-title')
    await expect(first).toHaveTextContent('Lanterns Over Kasumi')
    await expect(canvas.queryByText(/in progress/)).toBeNull()
  },
}

/** Hundreds of chapters: ranges in the row, chips when it opens, and the rest on request. */
export const ManyChaptersOfOneSeries: Story = {
  parameters: {
    msw: [
      http.get(api('/queue/series'), () =>
        HttpResponse.json({
          running: [downloadingItem],
          series: [
            waitingSeries(1, { running: true }),
            waitingSeries(6, {
              ranges: [{ from: 1, to: 4 }, { from: 7, to: 7 }, { from: 9.5, to: 9.5 }, { from: 12, to: 20 }],
              moreRanges: 3,
              sources: [{ name: 'mangadex', count: 60 }, { name: 'comick', count: 4 }],
              next: true,
            }),
          ],
          total: 2,
          waiting: 176,
          queueSeconds: 3 * 3600,
        }),
      ),
      http.get(api('/queue/series/:id/waiting'), () =>
        HttpResponse.json(
          Array.from({ length: 88 }, (_, i) => ({ ...queueItems[4], id: 9000 + i, chapterId: 9000 + i, chapterNumber: String(42 + i) })),
        ),
      ),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('Then Ch. 42–129, done in about 2h')).toBeVisible()
    await expect(canvas.getByText('Ch. 1–4, 7, 9.5, 12–20 and more')).toBeVisible()
    await expect(canvas.getByText('MangaDex and 1 more')).toBeVisible()
    await expect(canvas.getAllByText('Next')).toHaveLength(1)
    await userEvent.click(canvas.getByRole('button', { name: 'Chapters of Lanterns Over Kasumi' }))
    await waitFor(() => expect(canvasElement.querySelectorAll('.queue-chips .history-chip')).toHaveLength(25))
    await userEvent.click(canvas.getByRole('button', { name: 'and 63 more' }))
    await waitFor(() => expect(canvasElement.querySelectorAll('.queue-chips .history-chip')).toHaveLength(88))
  },
}

const calls = fn()

/** One press puts the series first, and Undo hands back what the server gave for it. */
export const DownloadNext: Story = {
  beforeEach: () => {
    calls.mockClear()
  },
  parameters: {
    msw: [
      http.post(api('/queue/series/:id/next'), ({ params }) => {
        calls('next', params.id)
        return HttpResponse.json({ moved: 33, undo: 'token', resumed: false })
      }),
      http.post(api('/queue/series/:id/next/:undo/undo'), ({ params }) => {
        calls('undo', params.id, params.undo)
        return HttpResponse.json({ restored: 33, paused: false })
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Download Lanterns Over Kasumi next' }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByText('Next, 33 chapters moved up')).toBeVisible()
    await userEvent.click(await body.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(calls).toHaveBeenCalledWith('undo', '1', 'token'))
  },
}

/** A paused series has Resume in place of its time, and Download next resumes it and says so. */
export const PausedSeriesNext: Story = {
  parameters: {
    msw: [
      http.get(api('/queue/series'), () =>
        HttpResponse.json({
          running: [],
          series: [waitingSeries(1), waitingSeries(9, { hold: 'series', paused: true, seconds: null })],
          total: 2,
          waiting: 176,
          queueSeconds: 7200,
        }),
      ),
      http.post(api('/queue/series/:id/next'), () => HttpResponse.json({ moved: 88, undo: 'token', resumed: true })),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('button', { name: /^Resume downloads for / })).toBeVisible()
    const paused = canvasElement.querySelectorAll<HTMLElement>('.queue-row')[1]
    await expect(within(paused).getByText('Paused')).toBeVisible()
    await userEvent.click(within(paused).getByRole('button', { name: /^More actions for / }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Download next' }))
    await expect(await body.findByText('Resumed and next, 88 chapters moved up')).toBeVisible()
  },
}

/** All of a series goes on one press, because the server can put every chapter back. */
export const RemoveSeriesUndo: Story = {
  beforeEach: () => {
    calls.mockClear()
  },
  parameters: {
    msw: [
      http.delete(api('/queue/series/:id'), ({ params }) => {
        calls('remove', params.id)
        return HttpResponse.json({ removed: 600, undo: 'token' })
      }),
      http.post(api('/queue/series/:id/restore/:undo'), ({ params }) => {
        calls('restore', params.id, params.undo)
        return HttpResponse.json({ restored: 598, skipped: 2 })
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('heading', { name: 'Up next' })
    await userEvent.click(within(row(canvasElement, 'Lanterns Over Kasumi')).getByRole('button', { name: /^More actions for / }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Remove' }))
    await expect(body.queryByRole('dialog')).toBeNull()
    await expect(await body.findByText('600 chapters removed from the queue')).toBeVisible()
    await userEvent.click(await body.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(calls).toHaveBeenCalledWith('restore', '1', 'token'))
    await expect(await body.findByText(/^2 chapters stayed out/)).toBeVisible()
  },
}

/** More than eight series can be searched, and so can those past the end of the list. */
export const FindInTheQueue: Story = {
  parameters: {
    msw: [
      http.get(api('/queue/series'), ({ request }) => {
        const all = new URL(request.url).searchParams.has('all')
        return HttpResponse.json({
          running: [],
          series: [
            ...Array.from({ length: 10 }, (_, i) => waitingSeries(i + 1)),
            ...(all ? [{ ...waitingSeries(11), title: 'Past the end' }] : []),
          ],
          total: 512,
          waiting: 880,
          queueSeconds: 90_000,
        })
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('502 more series wait after these.')).toBeVisible()
    await userEvent.type(canvas.getByRole('textbox', { name: 'Find in the queue' }), 'kasumi')
    await waitFor(() => expect(canvasElement.querySelectorAll('.queue-row')).toHaveLength(1))
    await userEvent.type(canvas.getByRole('textbox', { name: 'Find in the queue' }), 'zzz')
    await userEvent.click(await canvas.findByText('Clear search'))
    await waitFor(() => expect(canvasElement.querySelectorAll('.queue-row')).toHaveLength(10))
    await userEvent.type(canvas.getByRole('textbox', { name: 'Find in the queue' }), 'past the end')
    await expect(await canvas.findByRole('link', { name: 'Past the end' })).toBeVisible()
  },
}

export const EmptyQueue: Story = {
  parameters: { msw: emptyQueue },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('heading', { name: 'All caught up' })).toBeVisible()
    await expect(await canvas.findByText('Every chapter you follow is on disk.')).toBeVisible()
    await expect(await canvas.findByText('in 14 minutes')).toBeVisible()
    await expect(await canvas.findByText(/^Last download/)).toBeVisible()
    const strip = canvasElement.querySelector('.figure-strip-reveal')
    await waitFor(() => expect(strip).toHaveAttribute('data-hidden'))
    await expect(strip).toHaveAttribute('inert')
  },
}

export const EmptyQueueWithMissingChapters: Story = {
  parameters: { msw: [http.get(api('/queue/idle'), () => HttpResponse.json({ ...idleQueue, missing: 18 })), ...emptyQueue] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Nothing is running' })).toBeVisible()
    await expect(await canvas.findByRole('link', { name: '18 chapters are missing' })).toHaveAttribute('href', '/library?completeness=behind')
  },
}

/** Only failures: nothing runs, and that is not called done. */
export const OnlyFailures: Story = {
  parameters: { msw: [...queueOf(failedItems, { queueSeconds: null }), ...emptyQueue.slice(2)] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Nothing is running' })).toBeVisible()
    await expect(await canvas.findByRole('heading', { name: 'Stopped' })).toBeVisible()
    await expect(canvas.queryByText('All caught up')).toBeNull()
  },
}

export const EmptyWhilePaused: Story = {
  parameters: { msw: [http.get(api('/queue/pause'), () => HttpResponse.json(pausedAll)), ...emptyQueue] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Nothing is running' })).toBeVisible()
    await expect(await canvas.findByText('Downloads paused', { ignore: '[inert] *' })).toBeVisible()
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

/** `/activity#queue` goes to what waits, also when what stands above it comes later. */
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
  play: async ({ canvas }) => {
    const heading = await canvas.findByRole('heading', { name: 'Up next' })
    await waitFor(() => expect(heading.ownerDocument.activeElement?.contains(heading)).toBe(true))
    await new Promise((resolve) => setTimeout(resolve, 900))
    await expect(heading.getBoundingClientRect().top).toBeLessThan(window.innerHeight / 2)
    await expect(heading.getBoundingClientRect().top).toBeGreaterThanOrEqual(0)
  },
}

/** On a phone everything but the chevron is in the menu, and nothing is wider than the page. */
export const QueueOnAPhone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('heading', { name: 'Up next' })
    const list = canvasElement.querySelector('.queue-list')!
    await expect(list.scrollWidth).toBeLessThanOrEqual(list.clientWidth)
    await expect(canvas.queryByRole('button', { name: /^Download .* next$/ })).toBeNull()
    await userEvent.click(within(row(canvasElement, 'Lanterns Over Kasumi')).getByRole('button', { name: /^More actions for / }))
    const body = within(canvasElement.ownerDocument.body)
    for (const name of ['Download next', 'Move up', 'Move down', 'Pause this series', 'Remove']) {
      await expect(await body.findByRole('menuitem', { name })).toBeVisible()
    }
  },
}

export const Loading: Story = {
  parameters: { msw: [http.get(api('/queue/series'), () => neverResolve())] },
}

export const QueueLoadFailed: Story = {
  parameters: { msw: [http.get(api('/queue/series'), () => failWith(500, 'The queue could not be read'))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The queue could not be read')).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const AllDownloadsPaused: Story = {
  parameters: {
    msw: [
      http.get(api('/queue/pause'), () => HttpResponse.json(pausedAll)),
      http.get(api('/queue/series'), () =>
        HttpResponse.json({
          running: [],
          series: [waitingSeries(1, { hold: 'all', seconds: null }), waitingSeries(6, { hold: 'all', seconds: null })],
          total: 2,
          waiting: 176,
          queueSeconds: null,
        }),
      ),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    // The page bar says it too, once the header has scrolled away.
    await expect(await canvas.findByText('Downloads paused', { ignore: '[inert] *' })).toBeVisible()
    await waitFor(() => expect(canvas.getAllByText('Paused')).toHaveLength(2))
    await expect(figure(canvasElement, 'Time left')).toBe('-')
  },
}

export const SourcesPaused: Story = {
  parameters: { msw: [http.get(api('/queue/pause'), () => HttpResponse.json(pausedSources))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Asura Scans paused')).toBeVisible()
  },
}

/** Why a series waits, in its row and in the menu of its chapter. */
export const WhyASeriesWaits: Story = {
  parameters: {
    msw: [
      ...queueOf([rateLimitedItem]),
      http.get(api('/queue/pause'), () => HttpResponse.json(pausedSeriesAndDisk)),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText(/^Rate limited on Asura Scans, next try at /)).toBeVisible()
    await userEvent.click(within(canvasElement.querySelector<HTMLElement>('.queue-list')!).getByRole('button', { name: /^Chapters of / }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Ch. 206' }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByText('Waiting for disk space')).toBeVisible()
    await expect(await body.findByText(/^Next check at /)).toBeVisible()
    await expect(await body.findByRole('menuitem', { name: 'Remove' })).toBeVisible()
  },
}

export const LongTitles: Story = {
  parameters: { msw: queueOf([longTitleItem, ...queueItems.slice(0, 4)]) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/The Unabridged Account of the Lamp Keepers/)).toBeVisible()
  },
}

export const ReaderView: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('heading', { name: 'Up next' })
    for (const name of [/^Pause downloads/, 'More queue actions', /^More actions for /, /^Download .* next$/]) {
      await expect(canvas.queryByRole('button', { name })).toBeNull()
    }
    await userEvent.click(canvas.getAllByRole('button', { name: /^Chapters of / })[0])
    await userEvent.click((await canvas.findAllByRole('button', { name: /^Ch\. / }))[0])
    await expect(within(canvasElement.ownerDocument.body).queryByRole('menuitem')).toBeNull()
  },
}

export const ClearQueueConfirm: Story = {
  parameters: {
    msw: [http.get(api('/queue/summary'), () => HttpResponse.json({ active: 12, queued: 8, waiting: 1, awaitingImport: 0, failed: 1 }))],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('heading', { name: 'Up next' })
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

/** The header offers it on every tab, so the question comes up on every tab. */
export const ClearQueueFromUpgrades: Story = {
  parameters: { ...upgradesTab, msw: upgradesData },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByText('Recent upgrades')
    await userEvent.click(await canvas.findByRole('button', { name: 'More queue actions' }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Clear queue' }))
    await expect(await body.findByRole('dialog', { name: /^Clear \d+ queued downloads?\?$/ })).toBeVisible()
  },
}

/** A release asks first, because the search would only find it again. */
export const RemoveTorrentRelease: Story = {
  parameters: { msw: queueOf([awaitingImportItem]) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^More actions for / }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Remove' }))
    const dialog = await body.findByRole('dialog', { name: /Remove this release\?/ })
    await waitFor(() => expect(within(dialog).getByRole('checkbox', { name: "Don't grab this release again" })).toBeChecked())
  },
}

/** A volume taken in place of chapters says so, and removing it warns that nothing queues them again. */
export const RemoveVolumeInPlaceOfChapters: Story = {
  parameters: { msw: queueOf([volumeInPlaceItem, ...queueItems]) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const card = (await canvas.findByText('In place of 5 chapters')).closest<HTMLElement>('.queue-card')!
    await expect(within(card).getByText('37%')).toBeVisible()
    await userEvent.click(within(card).getByRole('button', { name: /^More actions for / }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Remove' }))
    const dialog = await body.findByRole('dialog', { name: /Remove this release\?/ })
    await waitFor(() => expect(within(dialog).getByText(/^The 5 chapters it was taken in place of stay wanted/)).toBeVisible())
  },
}

const restored = fn()

/** One chapter goes on one click, and the toast's Undo asks the server to put it back. */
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
    const card = (await canvas.findByText('14 of 22 pages')).closest<HTMLElement>('.queue-card')!
    await userEvent.click(within(card).getByRole('button', { name: /^More actions for / }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Remove' }))
    await expect(body.queryByRole('dialog')).toBeNull()
    await expect(await body.findByText('Removed from the queue')).toBeVisible()
    await userEvent.click(await body.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(restored).toHaveBeenCalledWith(downloadingItem.id))
  },
}

export const ReviewParkedDownload: Story = {
  parameters: { msw: queueOf([awaitingImportItem]) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Downloads of / }))
    await userEvent.click(await canvas.findByRole('button', { name: /^Clockwork Tea House v01-v03/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Review' }))
    const dialog = await body.findByRole('dialog', { name: 'Review import' })
    await waitFor(async () => expect(await within(dialog).findByRole('checkbox', { name: 'Import Clockwork Tea House v01.cbz' })).toBeVisible())
  },
}

/** A picked run opens beside the list: its sources, its pages and each chapter with its own source. */
export const HistoryDetails: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const run = (await canvas.findByText('10 chapters')).closest('tr')!
    await userEvent.click(run)
    const pane = await within(canvasElement.ownerDocument.body).findByLabelText('Download details')
    await expect(await within(pane).findByText('10 completed.')).toBeVisible()
    await expect(within(pane).getByRole('button', { name: 'Read' })).toBeVisible()
    await expect(pane.querySelectorAll('.history-pane-chapters > li')).toHaveLength(10)
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(canvasElement.ownerDocument.body.querySelector('[aria-label="Download details"]')).toBeNull())
  },
}

/** Nothing has finished yet: the section is left out rather than shown empty. */
export const HistoryEmpty: Story = {
  parameters: {
    msw: [
      http.get(api('/queue/history/grouped'), () => HttpResponse.json(emptyGroups)),
      http.get(api('/queue/history'), () => HttpResponse.json(emptyPage)),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Up next' })).toBeVisible()
    await waitFor(() => expect(canvas.queryByRole('heading', { name: 'History' })).toBeNull())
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

export const HistoryPaging: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: '2' }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: '3' })).not.toBeInTheDocument())
  },
}

/** A series' burst is one row; opened, its chapters show as chips, the odd source dashed. */
export const HistoryGroupedRun: Story = {
  play: async ({ canvas, userEvent }) => {
    const run = (await canvas.findByText('10 chapters')).closest('tr')!
    await userEvent.click(within(run).getByRole('button', { name: /^Chapters of / }))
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
    await waitFor(() => expect(canvas.getByText('Recent upgrades')).toBeVisible())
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
