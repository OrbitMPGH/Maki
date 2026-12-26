import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse, type HttpHandler } from 'msw'
import { AfterSignIn } from '../../../../.storybook/AfterSignIn'
import { api, daysAgo, failWith, hoursAgo, neverResolve } from '../../../../.storybook/mocks/api'
import { settingsMsw } from '../../../../.storybook/mocks/settings'
import {
  backups,
  hostDesktop,
  imageCache,
  rootFolders,
  updateStatusAvailable,
  updateStatusCurrent,
} from '../../../../.storybook/mocks/settings/data'
import { onPhone } from '../../../../.storybook/phone'
import SettingsPage from '../../SettingsPage'

const status = (more: object = {}) =>
  http.get(api('/system/status'), () => HttpResponse.json({ version: '0.32.0', startTime: daysAgo(12), ...more }))
const at = (search: string, ...handlers: HttpHandler[]) => ({
  router: { path: '/settings', initialEntries: [`/settings?${search}`] },
  msw: settingsMsw(...handlers, status(), http.get(api('/system/health'), () => HttpResponse.json([]))),
})

const meta = {
  title: 'Pages/Settings/System tab',
  component: SettingsPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at('tab=system') },
  render: () => (
    <AfterSignIn>
      <SettingsPage />
    </AfterSignIn>
  ),
} satisfies Meta<typeof SettingsPage>

export default meta
type Story = StoryObj<typeof meta>

type Canvas = ReturnType<typeof within>
/** A row of the tab. The list of settings beside it has buttons with the same names. */
async function rowOf(canvas: Canvas, name: RegExp | string) {
  await canvas.findAllByRole('heading', { level: 2 })
  return within(document.querySelector<HTMLElement>('.settings-content')!).findByRole('button', { name }, { timeout: 5000 })
}
const body = () => within(document.body)

/** Docker, all well. */
export const Default: Story = {
  play: async ({ canvas }) => {
    for (const name of ['This server', 'Backup', 'Logs', 'Network and storage']) {
      await expect(await canvas.findByRole('heading', { name })).toBeVisible()
    }
    await expect(await canvas.findByText('Running for 12 days')).toBeVisible()
    await expect(await rowOf(canvas, 'Updates Up to date')).toBeVisible()
    await expect(await rowOf(canvas, /^Backups 3 kept, latest/)).toBeVisible()
    await expect(await rowOf(canvas, 'Schedule On, keeps 7 of each kind')).toBeVisible()
    await expect(await rowOf(canvas, 'What is written Information, 7 files of 20 MB')).toBeVisible()
    await expect(await rowOf(canvas, 'Network Set by the container')).toBeVisible()
    await expect(await rowOf(canvas, /^Library health/)).toBeVisible()
    await expect(await canvas.findByRole('link', { name: 'See them on Health' })).toBeVisible()
  },
}

/** The first minutes: no backup, no folder, nothing checked. */
export const Fresh: Story = {
  parameters: at(
    'tab=system',
    status({ startTime: hoursAgo(0.1) }),
    http.get(api('/system/backups'), () => HttpResponse.json([])),
    http.get(api('/rootfolder'), () => HttpResponse.json([])),
    http.get(api('/system/update'), () => HttpResponse.json({ ...updateStatusCurrent, checkedAt: null, latestVersion: null })),
  ),
  play: async ({ canvas }) => {
    await expect(await rowOf(canvas, 'Updates Not checked yet')).toBeVisible()
    await expect(await rowOf(canvas, /^Backups None yet/)).toBeVisible()
    await expect(await canvas.findByText('Not known')).toBeVisible()
  },
}

/** The tray build: a new version, two problems, an old backup, and only this computer. */
export const DesktopWithUpdate: Story = {
  parameters: at(
    'tab=system',
    http.get(api('/system/update'), () => HttpResponse.json({ ...updateStatusAvailable, runtime: 'desktop', isDocker: false })),
    http.get(api('/system/host'), () => HttpResponse.json(hostDesktop)),
    http.get(api('/system/backups'), () =>
      HttpResponse.json([{ ...backups[0], manifest: { ...backups[0].manifest, createdUtc: daysAgo(21) } }]),
    ),
    http.get(api('/rootfolder'), () => HttpResponse.json([{ ...rootFolders[1], freeSpace: 3 * 1024 ** 3 }])),
    http.get(api('/system/health'), () =>
      HttpResponse.json([
        { type: 'disk', severity: 'error', message: 'The drive is nearly full.' },
        { type: 'backup', severity: 'warning', message: 'The last backup is 21 days old.' },
      ]),
    ),
  ),
  play: async ({ canvas }) => {
    await expect(await rowOf(canvas, 'Updates 0.33.0 is available')).toBeVisible()
    await expect(await rowOf(canvas, 'Network This computer only')).toBeVisible()
    await expect(await canvas.findByRole('link', { name: /Server issues.*2|2.*Server issues|Show health/ })).toBeVisible()
  },
}

/** A rebuild of the posters is on its way, and a restart is waited for. */
export const Busy: Story = {
  parameters: at(
    'tab=system',
    http.get(api('/system/image-cache'), () =>
      HttpResponse.json({ ...imageCache, status: { ...imageCache.status, running: true, phase: 'covers', processed: 40, total: 320 } }),
    ),
    http.get(api('/system/host'), () => HttpResponse.json({ ...hostDesktop, configuredBindAddress: '*', configuredNetworkAccess: true })),
  ),
  play: async ({ canvas }) => {
    await expect(await rowOf(canvas, 'Image cache Rebuilding, 40 of 320')).toBeVisible()
    await expect(await rowOf(canvas, 'Network Waits for a restart')).toBeVisible()
  },
}

const PATHS = ['/system/backups', '/settings/backup', '/system/update', '/system/image-cache', '/health/options', '/logs/settings', '/system/host']

export const Loading: Story = {
  parameters: at('tab=system', ...PATHS.map((path) => http.get(api(path), neverResolve))),
  play: async ({ canvas, canvasElement }) => {
    await expect(await rowOf(canvas, 'Image cache')).toBeVisible()
    await expect(canvasElement.querySelector('.settings-summary-wait')).toBeVisible()
  },
}

export const FailedToLoad: Story = {
  parameters: at('tab=system', ...PATHS.map((path) => http.get(api(path), () => failWith(500)))),
  play: async ({ canvas, userEvent }) => {
    await expect(await rowOf(canvas, "Schedule Couldn't load")).toBeVisible()
    await userEvent.click(await rowOf(canvas, "Image cache Couldn't load"))
    await expect(await canvas.findByText("Couldn't load this section")).toBeVisible()
  },
}

/** The list of backups, and the question before one is put back. */
export const RestoreAsks: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^Backups 3 kept/))
    const list = within(await body().findByRole('dialog', { name: 'Backups' }))
    await userEvent.click((await list.findAllByRole('button', { name: 'Restore' }))[0])
    const question = within(await body().findByRole('dialog', { name: /^Restore maki-2026-10-19-0300\.zip/ }))
    await expect(await question.findByRole('button', { name: 'Restore & restart' })).toBeVisible()
  },
}

/** Six fields on a page, the typed ones with Save in its head. */
export const LogFields: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^What is written/))
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Files to keep' }), '0')
    await expect(await canvas.findByRole('button', { name: 'Save' })).toBeVisible()
    await expect(await canvas.findByRole('textbox', { name: 'Slow request (ms)' })).toBeVisible()
  },
}

/** A link from the backup's schedule to a line that is on another card's page. */
export const BackupFreshnessLink: Story = {
  parameters: at('tab=system&s=backup-freshness'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Back Library health' })).toBeVisible()
    await waitFor(() => expect(canvas.getAllByText('Backup freshness').some((el) => el.closest('[hidden], [inert]') === null)).toBe(true))
  },
}

export const Phone: Story = { ...onPhone(), parameters: { ...meta.parameters, ...onPhone().parameters }, play: Default.play }
export const PhoneDesktopWithUpdate: Story = {
  ...onPhone(),
  parameters: { ...DesktopWithUpdate.parameters, ...onPhone().parameters },
  play: DesktopWithUpdate.play,
}
