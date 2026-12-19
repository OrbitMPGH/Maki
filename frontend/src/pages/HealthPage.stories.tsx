import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { getFail, getHang, getJson } from '../../.storybook/mocks/api'
import { errorChecks, groupedChecks, overview, runningScan, runningWork, sourceFailures, verifyScan, warningChecks } from '../../.storybook/mocks/operations/health'
import { bodyOf, clickBtn, clickRole, isDisabled, isEnabled, noText, phoneViewport, route, seeRole, seeRoles, seeText, textPlay, withAfterSignIn } from '../../.storybook/storyHelpers'
import HealthPage from './HealthPage'

const meta = {
  component: HealthPage,
  tags: ['ai-generated'],
  decorators: [withAfterSignIn],
  parameters: { layout: 'fullscreen', ...route('/health', ['/health']) },
} satisfies Meta<typeof HealthPage>

export default meta
type Story = StoryObj<typeof meta>

const withOverview = (over: Parameters<typeof overview>[0]) => getJson('/health', overview(over))
const overviewParams = (over: Parameters<typeof overview>[0]) => ({ msw: [withOverview(over)] })

export const Healthy: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, 'System checks', /Everything is passing/, 'Image cache and backups')
    await expect(await canvas.findByRole('link', { name: 'Health settings' })).toHaveAttribute('href', '/settings?tab=system&s=health')
  },
}

export const RunningWork: Story = {
  parameters: { msw: [getJson('/health/running', runningWork)] },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Refresh metadata', { selector: '.health-running-row *' })).toBeVisible()
    await seeText(canvas, 'Preparing chapters ahead', 'Lighthouse Keeper/Lighthouse Keeper v03.cbz', 'Finding credit pages', '2,210 chapters left')
    await seeRoles(canvas, 'button', 'Pause pass', 'Pause', 'Pause downloads')
    await clickBtn(canvas, userEvent, /^Stop/)
    await isDisabled(canvas, 'button', /^Stopping/)
  },
}

export const RunningWorkOnPhone: Story = {
  parameters: { ...phoneViewport.parameters, msw: [getJson('/health/running', runningWork)] },
  globals: phoneViewport.globals,
  play: async ({ canvas }) => {
    const pause = await canvas.findByRole('button', { name: 'Pause pass' })
    const title = within(pause.closest('.health-running-row') as HTMLElement).getByText('Converting pages')
    await expect(pause.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth)
    await expect(pause.getBoundingClientRect().top).toBeGreaterThanOrEqual(title.getBoundingClientRect().bottom)
    await seeText(canvas, '1,204 of 5,318 files searched')
  },
}

export const NothingRunning: Story = {
  play: async ({ canvas, canvasElement }) => {
    await seeText(canvas, 'Running now')
    await expect(canvasElement.querySelector('.health-running-row')).toBeNull()
  },
}

export const ScheduledJobs: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeText(canvas, 'Scheduled jobs', 'Housekeeping')
    await noText(canvas, 'Import completed downloads')
    const showAll = await canvas.findByRole('button', { name: /^Show all \d+ jobs$/ })
    await expect(showAll).toHaveTextContent('Show all')
    await expect(showAll).toHaveAttribute('aria-expanded', 'false')
    await userEvent.click(showAll)
    await seeText(canvas, 'Import completed downloads')
    await expect(canvas.getByRole('button', { name: 'Show fewer' })).toHaveAttribute('aria-expanded', 'true')
    await clickBtn(within((await canvas.findByText('Housekeeping')).closest('tr') as HTMLElement), userEvent, /^Run now: /)
    await seeText(bodyOf(canvasElement), 'Started Housekeeping')
  },
}

export const ScheduledJobsOnPhone: Story = {
  ...phoneViewport,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const row = within((await canvas.findByText('Housekeeping')).closest('tr') as HTMLElement)
    const run = row.getByRole('button', { name: /^Run now: / })
    await expect(run.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth)
    await expect(row.getByText(/^in /)).toBeVisible()
    await userEvent.click(run)
    await seeText(bodyOf(canvasElement), 'Started Housekeeping')
  },
}

export const RunHeavyJobAsksFirst: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, /^Show all \d+ jobs$/)
    await clickBtn(within((await canvas.findByText('Build the search index')).closest('tr') as HTMLElement), userEvent, /^Run now: /)
    const body = bodyOf(canvasElement)
    await seeText(body, /keep the processor busy for an hour or more/)
    await clickBtn(body, userEvent, 'Start building')
    await seeText(body, 'Started Build the search index')
  },
}

export const ShowPassingChecks: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickRole(canvas, userEvent, 'switch', 'Show passing')
    await seeText(canvas, 'The database passed its integrity check', '/library/manga has 842 GB free (71%)')
  },
}

export const Warnings: Story = {
  parameters: overviewParams({ checks: warningChecks, openFindings: 4 }),
  play: async ({ canvas, canvasElement }) => {
    await seeText(canvas, '/library/manhwa has 38 GB free (9%), below the 10% warning level', /Acknowledged, hidden from the header badge/)
    await expect(canvasElement.querySelectorAll('.health-attention')).toHaveLength(3)
  },
}

export const Errors: Story = {
  parameters: overviewParams({ checks: errorChecks, openFindings: 12 }),
  play: async ({ canvas, canvasElement }) => {
    await seeText(canvas, 'The database reported a failed integrity check')
    await expect(canvasElement.querySelectorAll('.health-attention')).toHaveLength(5)
    await expect(canvas.getByRole('button', { name: 'Acknowledge all issues' })).toBeVisible()
  },
}

export const AcknowledgeAWarning: Story = {
  parameters: overviewParams({ checks: warningChecks }),
  play: async ({ canvas, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Acknowledge' }))[0])
    await seeText(canvas, 'System checks')
  },
}

export const GroupedWarnings: Story = {
  parameters: overviewParams({ checks: groupedChecks }),
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, '4 monitored series have no enabled sources', '3 series are failing to refresh from their sources')
    await expect((canvas.getByText('System checks').closest('.section-header') as HTMLElement).querySelector('.section-header-count')).toHaveTextContent('8')
    for (const name of ['Acknowledge all issues', 'Acknowledge all 4', 'Acknowledge all 2']) await expect(canvas.getByRole('button', { name })).toBeVisible()
    await clickBtn(canvas, userEvent, 'Show all 4 checks')
    await seeText(canvas, 'Bluefin Boys is monitored but has no enabled sources')
  },
}

export const GroupedRowWithItsOwnStatus: Story = {
  parameters: overviewParams({
    checks: groupedChecks.map((c) => (c.id === 'legacy:mapping:3' ? { ...c, status: 'error', message: 'Under the Willow Gate was removed from Comick' } : c)),
  }),
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Show all 3 checks')
    const matching = (await canvas.findByText('Under the Willow Gate was removed from Comick')).closest('.health-check') as HTMLElement
    const differing = canvas.getByText('Neon Shrine Maiden is failing to refresh from Comick').closest('.health-check') as HTMLElement
    await expect(matching).not.toHaveAttribute('data-own-status')
    await expect(matching.querySelector('.status-dot')).toBeNull()
    await expect(differing).toHaveAttribute('data-own-status')
    await expect(within(differing).getByText('Warning')).toBeVisible()
  },
}

export const SourceWithAffectedSeries: Story = {
  parameters: overviewParams({ checks: groupedChecks }),
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Show 3 affected series')
    await seeText(canvas, 'HTTP 403 while loading the chapter list')
    await isEnabled(canvas, 'button', 'Refresh')
  },
}

export const SourceRefreshing: Story = {
  parameters: { msw: [withOverview({ checks: groupedChecks }), getJson('/health/sources/:name', { ...sourceFailures, refreshing: true, done: 1, total: 3 })] },
  play: async ({ canvas }) => { await expect(await canvas.findByRole('button', { name: /Refreshing 1 of 3/ })).toHaveAttribute('data-loading') },
}

export const SourceRefreshStartsWithoutJump: Story = {
  parameters: { msw: [withOverview({ checks: groupedChecks }), getJson('/health/sources/:name', { ...sourceFailures, refreshing: true, done: 0, total: 0 })] },
  play: async ({ canvas }) => {
    const button = await canvas.findByRole('button', { name: /^Refreshing/ })
    await expect(button).toHaveAttribute('data-loading')
    const reserve = button.querySelector('.pending-reserve > [aria-hidden]') as HTMLElement
    await expect(reserve).toHaveTextContent('Refreshing 3 of 3')
    await expect(getComputedStyle(reserve).visibility).toBe('hidden')
    await expect(button).not.toHaveAccessibleName(/3 of 3/)
  },
}

export const ScanRunning: Story = {
  parameters: overviewParams({ scans: [runningScan, verifyScan], openFindings: 2 }),
  play: async ({ canvas }) => {
    await seeText(canvas, 'Index scan 7: running', 'Verify scan 8: pending')
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Cancel scan' })).toHaveLength(2))
  },
}

export const PartialScanError: Story = {
  parameters: overviewParams({ scans: [{ id: 9, status: 'partial', completed: 3100, total: 6200, verify: true, error: 'The scan stopped when /library/manhwa went offline' }] }),
  play: textPlay(/Last partial scan: The scan stopped/),
}
export const NoChecksYet: Story = { parameters: overviewParams({ checks: [], files: 0 }), play: textPlay('No checks yet') }
export const Loading: Story = { parameters: { msw: [getHang('/health')] } }
export const LoadFailed: Story = { parameters: { msw: [getFail('/health', 500, 'The health monitor is not running')] }, play: textPlay('The health monitor is not running') }

export const ScanMenu: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Scan files')
    const body = bodyOf(canvasElement)
    await waitFor(async () => expect(await body.findByRole('menuitem', { name: /Index/ })).toBeVisible())
    await waitFor(() => expect(body.getByRole('menuitem', { name: /Verify/ })).toBeVisible())
  },
}

export const CacheFactsLoading: Story = {
  parameters: { msw: [getHang('/system/image-cache')] },
  play: async ({ canvas, canvasElement }) => {
    await seeText(canvas, 'Missing posters')
    await expect(canvasElement.querySelectorAll('.health-fact-skeleton')).toHaveLength(3)
  },
}

export const CacheFactsFailed: Story = {
  parameters: { msw: [getFail('/system/image-cache', 500, 'Cache folder is not readable')] },
  play: async ({ canvas }) => {
    const title = await canvas.findByText("Couldn't load the image cache size", {}, { timeout: 5000 })
    await expect(title).toBeVisible()
    await expect(within(title.closest('[role="alert"]') as HTMLElement).getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const RebuildImageCache: Story = {
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, 'Missing posters')
    await clickBtn(canvas, userEvent, 'Rebuild missing images')
    await seeRole(canvas, 'link', 'Backup and cache tools')
  },
}
