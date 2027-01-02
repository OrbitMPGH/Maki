import { useLocation } from 'react-router-dom'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import type { HealthCheck, HideRequest } from '../../api/health'
import { layerHandlers } from '../../../.storybook/mocks/shell/use'
import {
  areasFrom,
  errorChecks,
  groupedChecks,
  hidingHandlers,
  needsChecks,
  needsEntries,
  overview,
  passingChecks,
  runningScan,
  runningWork,
  sourceFailures,
  verifyScan,
  warningChecks,
} from '../../../.storybook/mocks/operations/health'
import { AfterSignIn } from '../../../.storybook/AfterSignIn'
import HealthPage from './HealthPage'

const meta = {
  component: HealthPage,
  tags: ['ai-generated'],
  decorators: [(Story) => <AfterSignIn><Story /></AfterSignIn>],
  parameters: { layout: 'fullscreen', router: { path: '/health', initialEntries: ['/health'] } },
} satisfies Meta<typeof HealthPage>

export default meta
type Story = StoryObj<typeof meta>

/** The page's answer, and the areas worked out from the same checks. */
const withOverview = (over: Partial<ReturnType<typeof overview>>, areas: Parameters<typeof areasFrom>[2] = {}) => [
  http.get(api('/health'), () => HttpResponse.json(overview(over))),
  http.get(api('/health/areas'), () => HttpResponse.json(areasFrom(over.checks ?? passingChecks, [], areas))),
]

const inWindow = async (canvasElement: HTMLElement, name: string) =>
  within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name }))

export const Healthy: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Everything works' })).toBeVisible()
    await expect(canvas.getAllByText('Fine')).toHaveLength(6)
    await expect(canvas.getByText('Next check', { exact: false })).toHaveTextContent('Next check in 10m')
    await expect(await canvas.findByText('Everything is passing')).toBeVisible()
    await expect(await canvas.findByText('Kitsu answers again')).toBeVisible()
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

/** On a phone a running row's controls stand under its text and stay on screen. */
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
    await expect(await canvas.findByText('Nothing is running.')).toBeVisible()
    await expect(await canvas.findByText(/of 8 cores/)).toBeVisible()
    await expect(canvasElement.querySelector('.health-running-row, .progress-bar')).toBeNull()
  },
}

/** A phone opens on the verdict with one line for the areas that are fine, then what is open, then what runs by itself. */
export const Phone: Story = {
  globals: { viewport: { value: 'mobile2', isRotated: false } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const verdict = await canvas.findByRole('heading', { name: 'Everything works' })
    const checks = await canvas.findByRole('heading', { name: 'System checks' })
    const running = await canvas.findByRole('heading', { name: 'Running now' })
    const top = (el: Element) => el.getBoundingClientRect().top
    await expect(top(verdict)).toBeLessThan(top(checks))
    await expect(top(checks)).toBeLessThan(top(running))
    await expect(canvasElement.querySelector('.health-figures')).toBeNull()
    const library = canvas.getByText('214').closest('a') as HTMLElement
    await expect(library).not.toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: '6 areas are fine' }))
    await waitFor(() => expect(library).toBeVisible())
    await expect(library).toHaveAccessibleName(/^Library Fine 214 series ?, Open library$/)
    await waitFor(() => expect(library.getBoundingClientRect().height).toBeGreaterThanOrEqual(44))
    await expect(library.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth)
    await userEvent.click(canvas.getByRole('button', { name: 'More actions' }))
    await expect(
      await within(canvasElement.ownerDocument.body).findByRole('menuitem', { name: 'Health settings' }),
    ).toHaveAttribute('href', '/settings?tab=system&s=health')
  },
}

/** Only the areas with something to look at have a line, and the first thing that needs someone is in sight. */
export const PhoneWithTrouble: Story = {
  globals: { viewport: { value: 'mobile2', isRotated: false } },
  parameters: { msw: hidingHandlers(needsChecks, needsEntries, []) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const storage = await canvas.findByRole('button', { name: /^Storage Broken .* ?, Show checks$/ })
    await expect(canvas.getByRole('button', { name: /^Files Look 12 files with a problem ?, Show files$/ })).toBeVisible()
    await expect(canvas.getByRole('button', { name: '2 areas are fine' })).toHaveAttribute('aria-expanded', 'false')
    const row = canvasElement.querySelector('.needs-row') as HTMLElement
    await expect(row.getBoundingClientRect().top).toBeLessThan(600)
    await expect(within(row).getByRole('button', { name: 'Hide this problem' })).toHaveTextContent('Hide')
    await userEvent.click(storage)
    await expect(await inWindow(canvasElement, 'Storage')).toBeTruthy()
  },
}

/** The first answer about the areas knows of a problem the page doesn't have yet: nothing is claimed until both do. */
export const AreasAheadOfThePage: Story = {
  beforeEach: layerHandlers(() => {
    let asked = 0
    return [
      http.get(api('/health'), () => HttpResponse.json(overview({ checks: asked++ === 0 ? passingChecks : warningChecks }))),
      http.get(api('/health/areas'), () => HttpResponse.json(areasFrom(warningChecks))),
    ]
  }),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Nothing needs you' })).toBeVisible()
    await expect(canvas.queryByRole('heading', { name: 'Everything works' })).toBeNull()
    await expect(await canvas.findByRole('heading', { name: 'Open checks' })).toBeVisible()
  },
}

/** An area's cell opens the checks of that area alone. */
export const OneAreasChecks: Story = {
  parameters: { msw: withOverview({ checks: [...passingChecks, ...warningChecks.slice(3)] }) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Connections\s*Look/ }))
    const page = await inWindow(canvasElement, 'Connections')
    await expect(await page.findByText('FlareSolverr is not configured, 1 source needs it')).toBeVisible()
    await expect(page.getByText('The download client is reachable')).toBeVisible()
    await expect(page.queryByText('The database passed its integrity check')).toBeNull()
  },
}

export const ScheduledJobs: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    // The next four, without the running one and the ones that tick every few minutes.
    const next = (await canvas.findByRole('heading', { name: 'Up next' })).closest('.mantine-Stack-root') as HTMLElement
    await waitFor(() => expect(next.querySelectorAll('.health-line-end')).toHaveLength(4))
    await expect(within(next).queryByText('Import completed downloads')).toBeNull()
    await expect(within(next).queryByText('Refresh metadata')).toBeNull()
    await expect(within(next).getAllByRole('button', { name: /^Run now: / })).toHaveLength(4)
    const soonest = within(next).getAllByRole('button', { name: /^Run now: / })[0]
    const job = soonest.getAttribute('aria-label')!.replace('Run now: ', '')
    await userEvent.click(soonest)
    await expect(await within(canvasElement.ownerDocument.body).findByText(`Started ${job}`)).toBeVisible()
    await userEvent.click(within(next).getByRole('button', { name: 'All 9 jobs' }))
    const page = await inWindow(canvasElement, 'Scheduled jobs')
    await expect(await page.findByText('Import completed downloads')).toBeVisible()
    const row = page.getByText('Housekeeping').closest('tr') as HTMLElement
    await userEvent.click(within(row).getByRole('button', { name: /^Run now: / }))
    await expect(await within(canvasElement.ownerDocument.body).findByText('Started Housekeeping')).toBeVisible()
  },
}

/** On a phone every job keeps its Run now, with how often it repeats and its last and next run under the name. */
export const ScheduledJobsOnPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'All 9 jobs' }))
    const page = await inWindow(canvasElement, 'Scheduled jobs')
    const row = (await page.findByText('Housekeeping')).closest('tr') as HTMLElement
    const run = within(row).getByRole('button', { name: /^Run now: / })
    await waitFor(() => expect(run.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth))
    await expect(within(row).getByText(/^in /)).toBeVisible()
    await userEvent.click(run)
    // It waits behind the sheet for a moment, then stands above it.
    await waitFor(() => expect(within(row.ownerDocument.body).getByText('Started Housekeeping')).toBeVisible())
  },
}

export const RunHeavyJobAsksFirst: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'All 9 jobs' }))
    const body = within(canvasElement.ownerDocument.body)
    const row = (await body.findByText('Build the search index')).closest('tr') as HTMLElement
    await userEvent.click(within(row).getByRole('button', { name: /^Run now: / }))
    await expect(await body.findByText(/keep the processor busy for an hour or more/)).toBeVisible()
    await userEvent.click(body.getByRole('button', { name: 'Start building' }))
    await expect(await body.findByText('Started Build the search index')).toBeVisible()
  },
}

export const ShowPassingChecks: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'All checks' }))
    const page = await inWindow(canvasElement, 'All checks')
    await expect(await page.findByText('/library/manga has 842 GB free (71%)')).toBeVisible()
    await userEvent.click(page.getByRole('switch', { name: 'Show passing' }))
    await expect(page.queryByText('/library/manga has 842 GB free (71%)')).toBeNull()
    await expect(page.getByText('Everything is passing')).toBeVisible()
  },
}

export const Warnings: Story = {
  parameters: { msw: [...withOverview({ checks: warningChecks, openFindings: 4, openFiles: 4 })] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('/library/manhwa has 38 GB free (9%), below the 10% warning level')).toBeVisible()
    await expect(canvasElement.querySelectorAll('.health-check')).toHaveLength(3)
    await expect(await canvas.findByRole('heading', { name: 'Nothing needs you' })).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'All checks' }))
    const page = await inWindow(canvasElement, 'All checks')
    await expect(await page.findByText('Hidden until it gets worse')).toBeVisible()
  },
}

export const Errors: Story = {
  parameters: { msw: [...withOverview({ checks: errorChecks, openFindings: 12, openFiles: 9 })] },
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
    // It leaves the column, and its hidden row stands among all checks.
    await waitFor(() => expect(canvas.queryByText('The metadata refresh job failed', { selector: '.health-check *' })).toBeNull())
    await waitFor(() => expect(canvas.getByRole('button', { name: 'All checks' })).toHaveFocus())
    await userEvent.click(canvas.getByRole('button', { name: 'All checks' }))
    const all = await inWindow(canvasElement, 'All checks')
    const row = () => rowOf('The metadata refresh job failed', all)
    await waitFor(() => expect(within(row()).getByText(words)).toBeVisible())
    await userEvent.click(within(row()).getByRole('button', { name: 'Show again' }))
    await waitFor(() => expect(sent.at(-1)).toEqual({ ids: ['job:metadata'], for: null }))
    await waitFor(() => expect(row()).not.toHaveAttribute('data-hidden'))
    await waitFor(() => expect(within(row()).getByRole('button', { name: 'Hide this problem' })).toHaveFocus())
  }

/** What needs someone, the areas it is in, and what to start with. */
export const NeedsSomeone: Story = {
  beforeEach: hiding(needsChecks),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('heading', { name: '3 things need you' })).toBeVisible()
    await expect(canvas.getByText(/^Start with: /)).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^Storage\s*Broken/ })).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^Files\s*Look\s*12\s*files with a problem/ })).toBeVisible()
    await expect(await canvas.findByRole('heading', { name: 'Other open checks' })).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'All checks' }))
    const page = await inWindow(canvasElement, 'All checks')
    // In the window nothing is left out because the group has it.
    await expect(await page.findByText('/library/manga is missing or not writable')).toBeVisible()
    await expect(page.getByText('The database passed its integrity check')).toBeVisible()
  },
}

let answer = () => {}

/** A reload further down the page: what needs someone comes late, and the verdict doesn't wait for the top. */
export const ReloadedFurtherDown: Story = {
  beforeEach: layerHandlers(() => {
    const scrolled = new Promise<void>((resolve) => (answer = resolve))
    return [
      http.get(api('/needs-you'), async () => {
        await scrolled
        return undefined
      }),
      ...hidingHandlers(needsChecks, needsEntries, []),
    ]
  }),
  play: async ({ canvas, canvasElement }) => {
    const page = canvasElement.ownerDocument
    page.body.style.minHeight = '300vh'
    try {
      page.defaultView!.scrollTo(0, 200)
      await waitFor(() => expect(page.defaultView!.scrollY).toBeGreaterThan(100))
      await canvas.findByRole('heading', { name: 'Up next' })
      await expect(canvas.queryByRole('heading', { name: '3 things need you' })).toBeNull()
      answer()
      await expect(await canvas.findByRole('heading', { name: '3 things need you' })).toBeInTheDocument()
      await expect(canvas.getByRole('heading', { name: /^Needs you/ })).toBeInTheDocument()
      await expect(page.defaultView!.scrollY).toBeGreaterThan(100)
    } finally {
      page.body.style.minHeight = ''
    }
  },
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
    // Hidden, they count nowhere: not in the headline, not in their area.
    await expect(await canvas.findByRole('heading', { name: '2 things need you' })).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Storage\s*Fine/ })).toBeVisible())
    await expect(await page.findByText('3 checks')).toBeVisible()
    await userEvent.click(await page.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(sent.at(-1)).toEqual({ ids: ['root:1', 'legacy:root:1', 'staging:1'], for: null }))
    await expect(await canvas.findByRole('heading', { name: '3 things need you' })).toBeVisible()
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
    await userEvent.click(await canvas.findByRole('button', { name: 'All checks' }))
    await userEvent.click(await page.findByRole('button', { name: 'Show again' }))
    await waitFor(() => expect(sent).toEqual([{ ids: ['job:metadata'], for: null }]))
    await userEvent.click(await page.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(sent.at(-1)).toEqual({ ids: ['job:metadata'], for: 'week', until: oldWeek }))
  },
}

export const HideAll: Story = {
  beforeEach: hiding(needsChecks),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: 'All checks' }))
    await userEvent.click(await page.findByRole('button', { name: 'More actions for the checks' }))
    await userEvent.click(await page.findByRole('menuitem', { name: 'Hide all until they get worse' }))
    await waitFor(() => expect(sent).toHaveLength(1))
    await expect(sent[0]).toEqual({ ids: needsChecks.slice(0, 5).map((c) => c.id), for: 'worse' })
    await waitFor(() => expect(page.getAllByRole('button', { name: 'Show again' })).toHaveLength(5))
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
  parameters: { msw: [...withOverview({ checks: groupedChecks })] },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('4 monitored series have no enabled sources')).toBeVisible()
    await expect(await canvas.findByText('3 series are failing to refresh from their sources')).toBeVisible()
    const header = canvas.getByText('Open checks').closest('.section-header') as HTMLElement
    await expect(header.querySelector('.section-header-count')).toHaveTextContent('8')
    await userEvent.click(await canvas.findByRole('button', { name: 'Show all 4 checks' }))
    await expect(await canvas.findByText('Bluefin Boys is monitored but has no enabled sources')).toBeVisible()
  },
}

/** A grouped row repeats no status the group shows, and keeps its own when it differs: one error makes the group an error, and the warnings under it say so. */
export const GroupedRowWithItsOwnStatus: Story = {
  parameters: {
    msw: [
      ...withOverview({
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
  parameters: { msw: [...withOverview({ checks: groupedChecks })] },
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
      ...withOverview({ checks: groupedChecks }),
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
      ...withOverview({ checks: groupedChecks }),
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
  parameters: { msw: [...withOverview({ scans: [runningScan, verifyScan], openFindings: 2, openFiles: 1 })] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Index scan 7: Running')).toBeVisible()
    await expect(await canvas.findByText('Verify scan 8: Pending')).toBeVisible()
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Cancel scan' })).toHaveLength(2))
  },
}

export const PartialScanError: Story = {
  parameters: {
    msw: [...withOverview({ scanNotes: ['The last scan skipped /library/manhwa: it was offline.'] })],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The last scan skipped /library/manhwa: it was offline.')).toBeVisible()
  },
}

/** A scan from before reasons were stored keeps the English text it was written with. */
export const PartialScanFromBefore: Story = {
  parameters: { msw: [...withOverview({ scanNoteStored: 'Root 1: Root folder unavailable' })] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Last partial scan: Root 1: Root folder unavailable')).toBeVisible()
  },
}

export const NoChecksYet: Story = {
  parameters: {
    msw: withOverview(
      { checks: [], files: 0 },
      {
        checkedAt: null,
        areas: areasFrom([]).areas.map((area) => ({ ...area, state: 'unchecked', value: 0 })),
      },
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No checks yet')).toBeVisible()
    const verdict = (await canvas.findByRole('heading', { name: 'Not checked yet' })).closest('.health-verdict') as HTMLElement
    await expect(within(verdict).getByRole('button', { name: 'Check now' })).toBeVisible()
    await expect(within(verdict).getAllByText('Not checked')).toHaveLength(6)
    await expect(canvas.queryByText('Everything works')).toBeNull()
  },
}

/** The first check is running: nothing is known yet, and nothing is claimed. */
export const FirstCheckRunning: Story = {
  parameters: {
    msw: withOverview(
      { checks: [], files: 0 },
      { checkedAt: null, checking: true, areas: areasFrom([]).areas.map((area) => ({ ...area, state: 'unchecked', value: 0 })) },
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Checking' })).toBeVisible()
  },
}

/** The folder is offline, so its files wait and nobody is asked about them. */
export const FilesOnHold: Story = {
  parameters: {
    msw: withOverview(
      {},
      { areas: areasFrom(passingChecks).areas.map((area) => (area.id === 'files' ? { ...area, state: 'hold', figure: 'onHold', value: 3553 } : area)) },
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Files\s*On hold\s*3,553\s*files wait for their folder/ })).toBeVisible()
    await expect(canvas.queryByText('Everything works')).toBeNull()
  },
}

/** Without an answer about the areas the panel says so and can ask again. The rest of the page stays. */
export const AreasFailed: Story = {
  parameters: { msw: [http.get(api('/health/areas'), () => failWith(500, 'The database is locked'))] },
  play: async ({ canvas }) => {
    const title = await canvas.findByText("Couldn't load the state of the server", {}, { timeout: 5000 })
    await expect(within(title.closest('[role="alert"]') as HTMLElement).getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(canvas.getByRole('heading', { name: 'Running now' })).toBeVisible()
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

/** A later check that fails is said over the Overview, and nowhere else. */
export const OverviewErrorStaysOnItsTab: Story = {
  parameters: {
    msw: [http.get(api('/health'), () => HttpResponse.json(overview({})), { once: true }), http.get(api('/health'), () => failWith(500, 'The health monitor is not running'))],
  },
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('heading', { name: 'Everything works' })
    await userEvent.click(await canvas.findByRole('button', { name: 'Check now' }))
    await expect(await canvas.findByRole('alert')).toHaveTextContent('The health monitor is not running')
    await userEvent.click(canvas.getByRole('tab', { name: /^Files/ }))
    await waitFor(() => expect(canvas.queryByText('The health monitor is not running')).toBeNull())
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

/** The Files cell leads to the open problems, and the Files tab's state filter is kept in the address. */
export const CellsLeadToTheirLists: Story = {
  decorators: [
    (Story) => (
      <>
        <LocationProbe />
        <Story />
      </>
    ),
  ],
  parameters: {
    msw: [...withOverview({ checks: errorChecks, openFindings: 6, openFiles: 5 })],
    router: { path: '/health', initialEntries: ['/health?tab=files&state=ignored'] },
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const search = () => canvasElement.ownerDocument.querySelector('[data-testid="location"]')?.textContent
    await expect(await canvas.findByRole('button', { name: /^State.*Ignored/ })).toBeVisible()
    await userEvent.click(canvas.getByRole('tab', { name: 'Overview' }))
    await userEvent.click(await canvas.findByRole('button', { name: /^Files.*, Show files$/ }))
    await expect(await canvas.findByRole('button', { name: /^State.*Open/ })).toBeVisible()
    await expect(search()).toBe('?tab=files&state=open')
    await expect(canvas.getByRole('tab', { name: /^Files\s*5$/ })).toHaveAttribute('aria-selected', 'true')
  },
}
