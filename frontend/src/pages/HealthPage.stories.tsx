import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import {
  errorChecks,
  groupedChecks,
  overview,
  runningScan,
  runningWork,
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

export const NothingRunning: Story = {
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Running now')).toBeVisible()
    await expect(canvasElement.querySelector('.health-running-row')).toBeNull()
  },
}

export const ScheduledJobs: Story = {
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Scheduled jobs')).toBeVisible()
    await expect(await canvas.findByText('Housekeeping')).toBeVisible()
    await expect(canvas.queryByText('Import completed downloads')).toBeNull()
    await userEvent.click(await canvas.findByRole('button', { name: 'Show all 9 jobs' }))
    await expect(await canvas.findByText('Import completed downloads')).toBeVisible()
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
    await userEvent.click(await canvas.findByRole('button', { name: 'Show all 9 jobs' }))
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
  parameters: { msw: [withOverview({ checks: warningChecks, openFindings: 4 })] },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('/library/manhwa has 38 GB free (9%), below the 10% warning level')).toBeVisible()
    await expect(canvasElement.querySelectorAll('.health-attention')).toHaveLength(3)
    await expect(await canvas.findByText(/Acknowledged, hidden from the header badge/)).toBeVisible()
  },
}

export const Errors: Story = {
  parameters: { msw: [withOverview({ checks: errorChecks, openFindings: 12 })] },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('The database reported a failed integrity check')).toBeVisible()
    await expect(canvasElement.querySelectorAll('.health-attention')).toHaveLength(5)
    await expect(canvas.getByRole('button', { name: 'Acknowledge all issues' })).toBeVisible()
  },
}

export const AcknowledgeAWarning: Story = {
  parameters: { msw: [withOverview({ checks: warningChecks })] },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Acknowledge' }))[0])
    await expect(await canvas.findByText('System checks')).toBeVisible()
  },
}

export const GroupedWarnings: Story = {
  parameters: { msw: [withOverview({ checks: groupedChecks })] },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('4 monitored series have no enabled sources')).toBeVisible()
    await expect(await canvas.findByText('3 series are failing to refresh from their sources')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Show all 4 checks' }))
    await expect(await canvas.findByText('Bluefin Boys is monitored but has no enabled sources')).toBeVisible()
  },
}

export const SourceWithAffectedSeries: Story = {
  parameters: { msw: [withOverview({ checks: groupedChecks })] },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Show 3 affected series' }))
    await expect(await canvas.findByText('HTTP 403 while loading the chapter list')).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Refresh' })).toBeEnabled())
  },
}

export const ScanRunning: Story = {
  parameters: { msw: [withOverview({ scans: [runningScan, verifyScan], openFindings: 2 })] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Index scan 7: running')).toBeVisible()
    await expect(await canvas.findByText('Verify scan 8: pending')).toBeVisible()
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Cancel scan' })).toHaveLength(2))
  },
}

export const PartialScanError: Story = {
  parameters: {
    msw: [withOverview({ scans: [{ id: 9, status: 'partial', completed: 3100, total: 6200, verify: true, error: 'The scan stopped when /library/manhwa went offline' }] })],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Last partial scan: The scan stopped/)).toBeVisible()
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

export const RebuildImageCache: Story = {
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Missing posters')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Rebuild missing images' }))
    await expect(await canvas.findByRole('link', { name: 'Backup and cache tools' })).toBeVisible()
  },
}
