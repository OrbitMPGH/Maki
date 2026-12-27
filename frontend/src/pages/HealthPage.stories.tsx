import { useLocation } from 'react-router-dom'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import type { HealthCheck, HideRequest } from '../api/health'
import { layerHandlers } from '../../.storybook/mocks/shell/use'
import {
  errorChecks,
  groupedChecks,
  hidingHandlers,
  needsChecks,
  needsEntries,
  overview,
  runningScan,
  runningWork,
  sourceFailures,
  verifyScan,
  warningChecks,
} from '../../.storybook/mocks/operations/health'
import { AfterSignIn } from '../../.storybook/AfterSignIn'
import HealthPage from './HealthPage'

const meta = {
  component: HealthPage,
  tags: ['ai-generated'],
  decorators: [(Story) => <AfterSignIn><Story /></AfterSignIn>],
  parameters: { layout: 'fullscreen', router: { path: '/health', initialEntries: ['/health'] } },
} satisfies Meta<typeof HealthPage>

export default meta
type Story = StoryObj<typeof meta>

const withOverview = (over: Parameters<typeof overview>[0]) => http.get(api('/health'), () => HttpResponse.json(overview(over)))

export const Healthy: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('System checks')).toBeVisible()
    await expect(await canvas.findByText(/Everything is passing/)).toBeVisible()
    await expect(await canvas.findByText('Image cache and backups')).toBeVisible()
    await expect(await canvas.findByRole('link', { name: 'Health settings' })).toHaveAttribute(
      'href',
      '/settings?tab=system&s=health',
    )
  },
}

export const RunningWork: Story = {
  parameters: { msw: [http.get(api('/health/running'), () => HttpResponse.json(runningWork))] },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Refresh metadata', { selector: '.health-running-row *' })).toBeVisible()
    await expect(await canvas.findByText('Preparing chapters ahead')).toBeVisible()
    await expect(await canvas.findByText('Lighthouse Keeper/Lighthouse Keeper v03.cbz')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Pause pass' })).toBeVisible()
    await expect(await canvas.findByText('Finding credit pages')).toBeVisible()
    await expect(await canvas.findByText('2,210 chapters left')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Pause' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Pause downloads' })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: /^Stop/ }))
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Stopping/ })).toBeDisabled())
  },
}

/** On a phone a running row's controls take their own line under its text and stay on screen. */
export const RunningWorkOnPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' }, msw: [http.get(api('/health/running'), () => HttpResponse.json(runningWork))] },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas }) => {
    const pause = await canvas.findByRole('button', { name: 'Pause pass' })
    const row = pause.closest('.health-running-row') as HTMLElement
    const title = within(row).getByText('Converting pages')
    await expect(pause.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth)
    await expect(pause.getBoundingClientRect().top).toBeGreaterThanOrEqual(title.getBoundingClientRect().bottom)
    await expect(await canvas.findByText('1,204 of 5,318 files searched')).toBeVisible()
  },
}

export const NothingRunning: Story = {
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Running now')).toBeVisible()
    await expect(canvasElement.querySelector('.health-running-row')).toBeNull()
  },
}

/** A phone opens on what needs someone: three figures in a row, the checks, then an idle server on one line. */
export const Phone: Story = {
  globals: { viewport: { value: 'mobile2', isRotated: false } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const running = await canvas.findByRole('heading', { name: 'Running now' })
    await waitFor(() => expect(running.parentElement).toHaveTextContent(/of \d+ cores/))
    const checks = await canvas.findByText('System checks')
    await expect(checks.getBoundingClientRect().top).toBeLessThan(running.getBoundingClientRect().top)
    const figures = [...canvasElement.querySelectorAll('.health-figures > .figure-strip-item')]
    await expect(new Set(figures.map((f) => f.getBoundingClientRect().top)).size).toBe(1)
    await userEvent.click(canvas.getByRole('button', { name: 'More actions' }))
    await expect(
      await within(canvasElement.ownerDocument.body).findByRole('menuitem', { name: 'Health settings' }),
    ).toHaveAttribute('href', '/settings?tab=system&s=health')
  },
}

export const ScheduledJobs: Story = {
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Scheduled jobs')).toBeVisible()
    await expect(await canvas.findByText('Housekeeping')).toBeVisible()
    await expect(canvas.queryByText('Import completed downloads')).toBeNull()
    // The visible label is "Show all"; the name carries the count, and the expanded state follows.
    const showAll = await canvas.findByRole('button', { name: /^Show all \d+ jobs$/ })
    await expect(showAll).toHaveTextContent('Show all')
    await expect(showAll).toHaveAttribute('aria-expanded', 'false')
    await userEvent.click(showAll)
    await expect(await canvas.findByText('Import completed downloads')).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Show fewer' })).toHaveAttribute('aria-expanded', 'true')
    const row = (await canvas.findByText('Housekeeping')).closest('tr') as HTMLElement
    await userEvent.click(within(row).getByRole('button', { name: /^Run now: / }))
    await expect(await within(canvas.getByText('Housekeeping').ownerDocument.body).findByText('Started Housekeeping')).toBeVisible()
  },
}

/** On a phone every job keeps its Run now, with how often it repeats and its last and next run under the name. */
export const ScheduledJobsOnPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, userEvent }) => {
    const row = (await canvas.findByText('Housekeeping')).closest('tr') as HTMLElement
    const run = within(row).getByRole('button', { name: /^Run now: / })
    await expect(run.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth)
    await expect(within(row).getByText(/^in /)).toBeVisible()
    await userEvent.click(run)
    await expect(await within(row.ownerDocument.body).findByText('Started Housekeeping')).toBeVisible()
  },
}

export const RunHeavyJobAsksFirst: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Show all \d+ jobs$/ }))
    const row = (await canvas.findByText('Build the search index')).closest('tr') as HTMLElement
    await userEvent.click(within(row).getByRole('button', { name: /^Run now: / }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByText(/keep the processor busy for an hour or more/)).toBeVisible()
    await userEvent.click(body.getByRole('button', { name: 'Start building' }))
    await expect(await body.findByText('Started Build the search index')).toBeVisible()
  },
}

export const ShowPassingChecks: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('switch', { name: 'Show passing' }))
    await expect(await canvas.findByText('The database passed its integrity check')).toBeVisible()
    await expect(await canvas.findByText('/library/manga has 842 GB free (71%)')).toBeVisible()
  },
}

export const Warnings: Story = {
  parameters: { msw: [withOverview({ checks: warningChecks, openFindings: 4, openFiles: 4 })] },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('/library/manhwa has 38 GB free (9%), below the 10% warning level')).toBeVisible()
    await expect(canvasElement.querySelectorAll('.health-check:not([data-hidden])')).toHaveLength(3)
    await expect(await canvas.findByText('Hidden until it gets worse')).toBeVisible()
  },
}

export const Errors: Story = {
  parameters: { msw: [withOverview({ checks: errorChecks, openFindings: 12, openFiles: 9 })] },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('The database reported a failed integrity check')).toBeVisible()
    await expect(canvasElement.querySelectorAll('.health-check')).toHaveLength(5)
    await expect(canvas.getAllByText('Error')).toHaveLength(3)
  },
}

const sent: HideRequest[] = []

/** Answers the page, the group and the hide call from one list, and keeps what was asked for in `sent`. */
const hiding = (checks: HealthCheck[], entries = needsEntries) =>
  layerHandlers(() => {
    sent.length = 0
    return hidingHandlers(checks, entries, sent)
  })

const rowOf = (text: string, canvas: ReturnType<typeof within>) => canvas.getByText(text).closest('.health-check') as HTMLElement

const hideFor =
  (choice: string, how: string, words: RegExp): NonNullable<Story['play']> =>
  async ({ canvas, canvasElement, userEvent }) => {
    const page = within(canvasElement.ownerDocument.body)
    await canvas.findByText('The metadata refresh job failed')
    await userEvent.click(within(rowOf('The metadata refresh job failed', canvas)).getByRole('button', { name: 'Hide this problem' }))
    await userEvent.click(await page.findByRole('menuitem', { name: choice }))
    await waitFor(() => expect(sent).toEqual([{ ids: ['job:metadata'], for: how }]))
    const row = () => rowOf('The metadata refresh job failed', within(canvasElement.querySelector('.health-check[data-hidden]') as HTMLElement))
    await waitFor(() => expect(within(row()).getByText(words)).toBeVisible())
    await userEvent.click(within(row()).getByRole('button', { name: 'Show again' }))
    await waitFor(() => expect(sent.at(-1)).toEqual({ ids: ['job:metadata'], for: null }))
    await waitFor(() => expect(canvasElement.querySelector('.health-check[data-hidden]')).toBeNull())
  }

export const HideUntilItGetsWorse: Story = {
  beforeEach: hiding(needsChecks),
  play: hideFor('Until it gets worse', 'worse', /^Hidden until it gets worse$/),
}

export const HideForAWeek: Story = {
  beforeEach: hiding(needsChecks),
  play: hideFor('For a week', 'week', /^Hidden until \S+ .*\d/),
}

export const HideForGood: Story = {
  beforeEach: hiding(needsChecks),
  play: hideFor('For good', 'good', /^Hidden for good$/),
}

/** One row of the group stands for three checks and hides all three. File problems have no Hide. */
export const HideAGroupOfThree: Story = {
  beforeEach: hiding(needsChecks),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = within(canvasElement.ownerDocument.body)
    // The folder, the source, and the job in the list below.
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Hide this problem' })).toHaveLength(3))
    await expect(canvas.queryByText('/library/manga is missing or not writable')).toBeNull()
    await userEvent.click(canvas.getAllByRole('button', { name: 'Hide this problem' })[0])
    await userEvent.click(await page.findByRole('menuitem', { name: 'For good' }))
    await waitFor(() => expect(sent).toEqual([{ ids: ['root:1', 'legacy:root:1', 'staging:1'], for: 'good' }]))
    await expect(await canvas.findByText('/library/manga is missing or not writable')).toBeVisible()
    await expect(await page.findByText('3 checks')).toBeVisible()
    await userEvent.click(await page.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(sent.at(-1)).toEqual({ ids: ['root:1', 'legacy:root:1', 'staging:1'], for: null }))
    await waitFor(() => expect(canvas.queryByText('/library/manga is missing or not writable')).toBeNull())
  },
}

const oldWeek = '2026-12-29T08:00:00Z'

/** Undo sends what was there before: the rest of a week that had already begun, not a new one. */
export const UndoSendsTheOldState: Story = {
  beforeEach: hiding(
    needsChecks.map((c) => (c.id === 'job:metadata' ? { ...c, acknowledged: true, hiddenFor: 'week' as const, hiddenUntil: oldWeek } : c)),
  ),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: 'Show again' }))
    await waitFor(() => expect(sent).toEqual([{ ids: ['job:metadata'], for: null }]))
    await userEvent.click(await page.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(sent.at(-1)).toEqual({ ids: ['job:metadata'], for: 'week', until: oldWeek }))
  },
}

export const HideAll: Story = {
  beforeEach: hiding(needsChecks),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: 'More actions for the checks' }))
    await userEvent.click(await page.findByRole('menuitem', { name: 'Hide all until they get worse' }))
    await waitFor(() => expect(sent).toHaveLength(1))
    await expect(sent[0]).toEqual({ ids: needsChecks.slice(0, 5).map((c) => c.id), for: 'worse' })
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Show again' })).toHaveLength(5))
  },
}

/** The list under a failing source of the group, and how far its refresh is. */
export const FailingSourceInTheGroup: Story = {
  parameters: {
    msw: [http.get(api('/health/sources/:name'), () => HttpResponse.json({ ...sourceFailures, refreshing: true, done: 1, total: 3 }))],
  },
  beforeEach: hiding(needsChecks),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Refreshing 1 of 3')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Show 3 affected series' }))
    await expect(await canvas.findByText('HTTP 403 while loading the chapter list')).toBeVisible()
  },
}

export const GroupedWarnings: Story = {
  parameters: { msw: [withOverview({ checks: groupedChecks })] },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('4 monitored series have no enabled sources')).toBeVisible()
    await expect(await canvas.findByText('3 series are failing to refresh from their sources')).toBeVisible()
    // The header counts what the panel lists: eight issues, not the passing check it hides.
    const header = canvas.getByText('System checks').closest('.section-header') as HTMLElement
    await expect(header.querySelector('.section-header-count')).toHaveTextContent('8')
    await userEvent.click(await canvas.findByRole('button', { name: 'Show all 4 checks' }))
    await expect(await canvas.findByText('Bluefin Boys is monitored but has no enabled sources')).toBeVisible()
  },
}

/** A grouped row repeats no status the group shows, and keeps its own when it differs: one error makes the group an error, and the warnings under it say so. */
export const GroupedRowWithItsOwnStatus: Story = {
  parameters: {
    msw: [
      withOverview({
        checks: groupedChecks.map((c) =>
          c.id === 'legacy:mapping:3'
            ? { ...c, status: 'error', message: 'Under the Willow Gate was removed from Comick' }
            : c,
        ),
      }),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Show all 3 checks' }))
    const matching = (await canvas.findByText('Under the Willow Gate was removed from Comick')).closest('.health-check') as HTMLElement
    const differing = canvas.getByText('Neon Shrine Maiden is failing to refresh from Comick').closest('.health-check') as HTMLElement
    await expect(matching).not.toHaveAttribute('data-own-status')
    await expect(matching.querySelector('.status-dot, .signal-status')).toBeNull()
    await expect(differing).toHaveAttribute('data-own-status')
    await expect(within(differing).getByText('Warning')).toBeVisible()
  },
}

export const SourceWithAffectedSeries: Story = {
  parameters: { msw: [withOverview({ checks: groupedChecks })] },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Show 3 affected series' }))
    await expect(await canvas.findByText('HTTP 403 while loading the chapter list')).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Refresh' })).toBeEnabled())
    // Idle, the button is only as wide as its own label; the count's width is held once it runs.
    await expect(canvas.getByRole('button', { name: 'Refresh' }).querySelector('.pending-reserve')).toBeNull()
  },
}

/** While a source refreshes, the button counts the series it has done. */
export const SourceRefreshing: Story = {
  parameters: {
    msw: [
      withOverview({ checks: groupedChecks }),
      http.get(api('/health/sources/:name'), () => HttpResponse.json({ ...sourceFailures, refreshing: true, done: 1, total: 3 })),
    ],
  },
  play: async ({ canvas }) => {
    const button = await canvas.findByRole('button', { name: /Refreshing 1 of 3/ })
    await expect(button).toHaveAttribute('data-loading')
  },
}

/** Before the first poll has a count, the running button already holds the width of its widest count. */
export const SourceRefreshStartsWithoutJump: Story = {
  parameters: {
    msw: [
      withOverview({ checks: groupedChecks }),
      http.get(api('/health/sources/:name'), () => HttpResponse.json({ ...sourceFailures, refreshing: true, done: 0, total: 0 })),
    ],
  },
  play: async ({ canvas }) => {
    const button = await canvas.findByRole('button', { name: /^Refreshing/ })
    await expect(button).toHaveAttribute('data-loading')
    const reserve = button.querySelector('.pending-reserve > [aria-hidden]') as HTMLElement
    await expect(reserve).toHaveTextContent('Refreshing 3 of 3')
    await expect(getComputedStyle(reserve).visibility).toBe('hidden')
    await expect(button).not.toHaveAccessibleName(/3 of 3/)
    // Both copies share one row, or the label sits off the button's centre line.
    const shown = reserve.previousElementSibling as HTMLElement
    await expect(shown.getBoundingClientRect().top).toBe(reserve.getBoundingClientRect().top)
  },
}

export const ScanRunning: Story = {
  parameters: { msw: [withOverview({ scans: [runningScan, verifyScan], openFindings: 2, openFiles: 1 })] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Index scan 7: Running')).toBeVisible()
    await expect(await canvas.findByText('Verify scan 8: Pending')).toBeVisible()
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Cancel scan' })).toHaveLength(2))
  },
}

export const PartialScanError: Story = {
  parameters: {
    msw: [withOverview({ scanNotes: ['The last scan skipped /library/manhwa: it was offline.'] })],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The last scan skipped /library/manhwa: it was offline.')).toBeVisible()
  },
}

/** A scan from before reasons were stored keeps the English text it was written with. */
export const PartialScanFromBefore: Story = {
  parameters: { msw: [withOverview({ scanNoteStored: 'Root 1: Root folder unavailable' })] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Last partial scan: Root 1: Root folder unavailable')).toBeVisible()
  },
}

export const NoChecksYet: Story = {
  parameters: { msw: [withOverview({ checks: [], files: 0 })] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No checks yet')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: [http.get(api('/health'), () => neverResolve())] },
}

export const LoadFailed: Story = {
  parameters: { msw: [http.get(api('/health'), () => failWith(500, 'The health monitor is not running'))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The health monitor is not running')).toBeVisible()
  },
}

export const ScanMenu: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Scan files' }))
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByRole('menuitem', { name: /Index/ })).toBeVisible())
    await waitFor(() => expect(body.getByRole('menuitem', { name: /Verify/ })).toBeVisible())
  },
}

/** The cache facts hold their place while the cache size loads. */
export const CacheFactsLoading: Story = {
  parameters: { msw: [http.get(api('/system/image-cache'), () => neverResolve())] },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Missing posters')).toBeVisible()
    await expect(canvasElement.querySelectorAll('.health-fact-skeleton')).toHaveLength(3)
  },
}

/** A failed cache size load says so and offers Retry instead of dropping the figures silently. */
export const CacheFactsFailed: Story = {
  parameters: { msw: [http.get(api('/system/image-cache'), () => failWith(500, 'Cache folder is not readable'))] },
  play: async ({ canvas }) => {
    const title = await canvas.findByText("Couldn't load the image cache size", {}, { timeout: 5000 })
    const alert = title.closest('[role="alert"]') as HTMLElement
    await expect(title).toBeVisible()
    await expect(within(alert).getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const RebuildImageCache: Story = {
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Missing posters')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Rebuild missing images' }))
    await expect(await canvas.findByRole('link', { name: 'Backup and cache tools' })).toBeVisible()
  },
}

function LocationProbe() {
  const { search } = useLocation()
  return <output data-testid="location" hidden>{search}</output>
}

/** The figures lead to what they count, and the Files tab's state filter is kept in the address. */
export const FiguresLeadToTheirLists: Story = {
  decorators: [
    (Story) => (
      <>
        <LocationProbe />
        <Story />
      </>
    ),
  ],
  parameters: {
    msw: [withOverview({ checks: errorChecks, openFindings: 6, openFiles: 5 })],
    router: { path: '/health', initialEntries: ['/health?tab=files&state=ignored'] },
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const search = () => canvasElement.ownerDocument.querySelector('[data-testid="location"]')?.textContent
    await expect(await canvas.findByRole('button', { name: /^State.*Ignored/ })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: /Open file problems\s*in 5 files\s*, Show files$/ }))
    await expect(await canvas.findByRole('button', { name: /^State.*Open/ })).toBeVisible()
    await expect(search()).toBe('?tab=files&state=open')
    await userEvent.click(canvas.getByRole('button', { name: /Server issues.*Go to checks$/ }))
    await waitFor(() => expect(canvas.getByRole('tab', { name: 'Overview' })).toHaveAttribute('aria-selected', 'true'))
    await waitFor(() => expect(canvasElement.ownerDocument.activeElement).toHaveClass('health-figure-target'))
  },
}
