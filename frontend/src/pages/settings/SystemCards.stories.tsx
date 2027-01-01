import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith, hoursAgo, neverResolve } from '../../../.storybook/mocks/api'
import { expectSaveAndUndo, storedRecord } from '../../../.storybook/mocks/settings/record'
import {
  backupSettings,
  imageCache,
  updateSettings,
  updateStatusAvailable,
  updateStatusCurrent,
} from '../../../.storybook/mocks/settings/data'
import { AfterSignIn } from '../../../.storybook/AfterSignIn'
import { BackupSection, HealthSettingsSection, ImageCacheSection, UpdatesSection } from './SystemCards'

const meta = {
  component: BackupSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 860 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof BackupSection>

export default meta
type Story = StoryObj<typeof meta>

const backup = storedRecord('/settings/backup', { retention: 9, scheduled: false })
const updates = storedRecord('/settings/updates', { checkForUpdates: false })
const health = storedRecord('/health/options', {
  automaticScanning: false,
  scanHour: 22,
  timeZone: 'Asia/Tokyo',
  scanWorkers: 6,
  warningPercent: 17,
  errorPercent: 8,
  warningGiB: 33,
  errorGiB: 11,
  backupDays: 21,
})

async function dialogOf(canvasElement: HTMLElement) {
  const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
  await waitFor(() => expect(dialog).toBeVisible())
  return within(dialog)
}

export const Backups: Story = {
  play: async ({ canvas, userEvent }) => {
    // The card shows the latest backup; the whole list opens in a modal.
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Restore' })).toHaveLength(1))
    // The schedule switch reads a different request than the backup list, which can land first.
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Back up on a schedule/ })).toBeChecked())
    await userEvent.click(await canvas.findByRole('button', { name: 'All backups (3)' }))
    const list = within(await within(document.body).findByRole('dialog', { name: 'Backups' }))
    await waitFor(() => expect(list.getAllByRole('button', { name: 'Restore' })).toHaveLength(3))
    await waitFor(() => expect(list.getAllByText('Scheduled')).toHaveLength(2))
    await expect(await list.findByText('Manual')).toBeVisible()
  },
}

export const NoBackupsYet: Story = {
  parameters: { msw: settingsMsw(http.get(api('/system/backups'), () => HttpResponse.json([]))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Back up now' })).toBeVisible()
    await expect(canvas.queryByRole('table')).toBeNull()
    await expect(await canvas.findByText('No backups yet')).toBeVisible()
  },
}

export const BackupsLoading: Story = {
  parameters: { msw: settingsMsw(http.get(api('/system/backups'), neverResolve)) },
  play: async ({ canvasElement, canvas }) => {
    // The latest backup's row keeps its place while the list loads, and the empty state waits.
    await waitFor(() => expect(canvasElement.querySelector('[aria-busy] .mantine-Skeleton-root')).not.toBeNull())
    await expect(canvas.queryByText('No backups yet')).toBeNull()
    await expect(canvas.getByRole('button', { name: 'Back up now' })).toBeVisible()
  },
}

export const BackupsFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/system/backups'), () => failWith(500))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load backups")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const BackUpNow: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Back up now' }))
    await expect(await within(document.body).findByText('Backup created')).toBeVisible()
  },
}

export const RestoreConfirm: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const [first] = await canvas.findAllByRole('button', { name: 'Restore' })
    await userEvent.click(first)
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByRole('button', { name: 'Restore & restart' })).toBeVisible()
    await expect(dialog.getByText('The current database, for 7 days')).toBeVisible()
    await userEvent.click(await dialog.findByRole('button', { name: 'Restore & restart' }))
    await expect(await within(document.body).findByText('Restore staged')).toBeVisible()
  },
}

export const RestoreFromUploadedFile: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('button', { name: 'Restore from file…' })
    const input = canvasElement.querySelector<HTMLInputElement>('input[type="file"]')!
    await userEvent.upload(input, new File(['zip'], 'maki-from-laptop.zip', { type: 'application/zip' }))
    const dialog = await dialogOf(canvasElement)
    await expect(dialog.getByRole('heading', { name: 'Restore maki-from-laptop.zip?' })).toBeVisible()
  },
}

export const RestoreRefused: Story = {
  parameters: {
    msw: settingsMsw(http.post(api('/system/backups/:name/restore'), () => failWith(409, 'This backup was made by a newer version of Maki.'))),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const [first] = await canvas.findAllByRole('button', { name: 'Restore' })
    await userEvent.click(first)
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await dialog.findByRole('button', { name: 'Restore & restart' }))
    await expect(await within(document.body).findByText('This backup was made by a newer version of Maki.')).toBeVisible()
  },
}

/** Esc closes the confirm on top of the backup list and leaves the list open. */
export const EscapeClosesOnlyTheConfirm: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^All backups/ }))
    const list = within(await within(document.body).findByRole('dialog', { name: 'Backups' }))
    const [first] = await list.findAllByRole('button', { name: 'Delete backup' })
    await userEvent.click(first)
    await within(document.body).findByRole('dialog', { name: /^Delete maki-.*\?$/ })
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(within(document.body).queryByRole('dialog', { name: /^Delete maki-.*\?$/ })).toBeNull())
    await expect(within(document.body).getByRole('dialog', { name: 'Backups' })).toBeVisible()
  },
}

export const DeleteBackupConfirm: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^All backups/ }))
    const list = within(await within(document.body).findByRole('dialog', { name: 'Backups' }))
    const [first] = await list.findAllByRole('button', { name: 'Delete backup' })
    await userEvent.click(first)
    const confirm = within(await within(document.body).findByRole('dialog', { name: /^Delete maki-.*\?$/ }))
    await expect(await confirm.findByRole('button', { name: 'Delete backup' })).toBeVisible()
  },
}

export const ScheduleOff: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/settings/backup'), () => HttpResponse.json({ ...backupSettings, scheduled: false }))),
  },
  play: async ({ canvas }) => {
    const toggle = await canvas.findByRole('switch', { name: /^Back up on a schedule/ })
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Backups to keep' })).toHaveValue('7'))
    await waitFor(() => expect(toggle).not.toBeChecked())
  },
}

/** The switch saves without the number that is typed and not saved, and leaves it in its field. */
export const ScheduleSavesAtOnce: Story = {
  parameters: { msw: settingsMsw(...backup.handlers) },
  beforeEach: () => backup.reset(),
  play: async ({ canvas, userEvent }) => {
    const keep = await canvas.findByRole('textbox', { name: 'Backups to keep' })
    await waitFor(() => expect(keep).toHaveValue('9'))
    await userEvent.clear(keep)
    await userEvent.type(keep, '4')
    await expect(await canvas.findByText('Backups to keep is not saved')).toBeVisible()
    await userEvent.click(canvas.getByRole('switch', { name: 'Back up on a schedule' }))
    await expectSaveAndUndo(backup, { scheduled: true }, canvas, userEvent)
    await expect(keep).toHaveValue('4')
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(backup.sent[2]).toEqual({ ...backup.seed, retention: 4 }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
  },
}

export const UpToDate: Story = {
  render: () => <UpdatesSection />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Up to date, last checked/)).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Check for updates/ })).toBeChecked())
  },
}

export const UpdateAvailableWithNotes: Story = {
  render: () => <UpdatesSection />,
  parameters: { msw: settingsMsw(http.get(api('/system/update'), () => HttpResponse.json(updateStatusAvailable))) },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Update available: 0.33.0')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: /What's new in 0.33.0/ }))
    const dialog = await within(document.body).findByRole('dialog', { name: /What's new in Maki 0.33.0/ })
    const bullet = await within(dialog).findByText('Offline reading keeps your place')
    await waitFor(() => expect(bullet).toBeVisible())
    await expect(within(dialog).getByText('Faster')).toBeVisible()
    await expect(within(dialog).getByRole('link', { name: '#42' })).toHaveAttribute('href', expect.stringContaining('/issues/42'))
  },
}

export const DesktopUpdateDownloading: Story = {
  render: () => <UpdatesSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/system/update'), () => HttpResponse.json({ ...updateStatusAvailable, isDocker: false, runtime: 'desktop' })),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Downloading the update in the background.')).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Restart to update' })).toBeDisabled())
  },
}

export const DesktopUpdateReady: Story = {
  render: () => <UpdatesSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/system/update'), () =>
        HttpResponse.json({ ...updateStatusAvailable, isDocker: false, runtime: 'desktop', updateReady: true }),
      ),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText(/Maki downloads updates in the background/)).toBeVisible()
    const restart = await canvas.findByRole('button', { name: 'Restart to update' })
    await waitFor(() => expect(restart).toBeEnabled())
    await userEvent.click(restart)
    await expect(await within(document.body).findByText(/Installing the update/)).toBeVisible()
  },
}

export const DevBuild: Story = {
  render: () => <UpdatesSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/system/update'), () => HttpResponse.json({ ...updateStatusCurrent, isDevBuild: true, isDocker: false, checkedAt: null })),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Unofficial build, update checks are skipped.')).toBeVisible()
    await expect(canvas.getByRole('switch', { name: 'Check for updates' })).toBeDisabled()
    await expect(canvas.queryByRole('button', { name: 'Check now' })).toBeNull()
  },
}

export const NeverChecked: Story = {
  render: () => <UpdatesSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/system/update'), () => HttpResponse.json({ ...updateStatusCurrent, checkedAt: null })),
      http.get(api('/settings/updates'), () => HttpResponse.json({ ...updateSettings, checkForUpdates: false })),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Not checked yet')).toBeVisible()
    const toggle = await canvas.findByRole('switch', { name: /^Check for updates/ })
    await waitFor(() => expect(toggle).not.toBeChecked())
  },
}

export const CheckForUpdatesSavesAtOnce: Story = {
  render: () => <UpdatesSection />,
  parameters: { msw: settingsMsw(...updates.handlers) },
  beforeEach: () => updates.reset(),
  play: async ({ canvas, userEvent }) => {
    const toggle = await canvas.findByRole('switch', { name: 'Check for updates' })
    await waitFor(() => expect(toggle).toBeEnabled())
    await userEvent.click(toggle)
    await expectSaveAndUndo(updates, { checkForUpdates: true }, canvas, userEvent)
    await waitFor(() => expect(toggle).not.toBeChecked())
  },
}

export const CheckNowFindsNothing: Story = {
  render: () => <UpdatesSection />,
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Check now' }))
    await expect(await within(document.body).findByText('Already up to date')).toBeVisible()
  },
}

export const CheckNowFindsRelease: Story = {
  render: () => <UpdatesSection />,
  parameters: {
    msw: settingsMsw(http.post(api('/settings/updates/check'), () => HttpResponse.json(updateStatusAvailable))),
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Check now' }))
    await expect(await within(document.body).findByText('Maki 0.33.0 is available')).toBeVisible()
  },
}

export const ImageCacheIdle: Story = {
  render: () => <ImageCacheSection />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Posters')).toBeVisible()
    await expect(await canvas.findByText(/2 of 98 series have no usable poster/)).toBeVisible()
    await expect(await canvas.findByText(/0 posters downloaded/)).toBeVisible()
  },
}

export const ImageCacheEverythingPresent: Story = {
  render: () => <ImageCacheSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/system/image-cache'), () =>
        HttpResponse.json({ ...imageCache, usage: { ...imageCache.usage, coversMissing: 0 }, status: { ...imageCache.status, finishedAt: null } }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/every series has one/)).toBeVisible()
    await expect(await canvas.findByText('Not run yet')).toBeVisible()
  },
}

export const ImageCacheRunning: Story = {
  render: () => <ImageCacheSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/system/image-cache'), () =>
        HttpResponse.json({
          ...imageCache,
          status: { ...imageCache.status, running: true, phase: 'covers', processed: 31, total: 98, startedAt: hoursAgo(0.1), finishedAt: null },
        }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Rebuilding posters, 31 of 98')).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Rebuild missing' })).toBeDisabled())
    await expect(await canvas.findByRole('progressbar')).toBeVisible()
  },
}

export const ImageCacheLastRunFailed: Story = {
  render: () => <ImageCacheSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/system/image-cache'), () =>
        HttpResponse.json({ ...imageCache, status: { ...imageCache.status, lastError: 'The metadata service rate limited the run.' } }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The metadata service rate limited the run.')).toBeVisible()
  },
}

export const ImageCacheRebuildAllConfirm: Story = {
  render: () => <ImageCacheSection />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Rebuild all' }))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByText(/This re-downloads the poster for all 98 series/)).toBeVisible()
    await userEvent.click(await dialog.findByRole('button', { name: 'Rebuild all' }))
    await expect(await within(document.body).findByText('Rebuilding image cache')).toBeVisible()
  },
}

export const LibraryHealth: Story = {
  render: () => (
    <AfterSignIn>
      <HealthSettingsSection />
    </AfterSignIn>
  ),
  play: async ({ canvas }) => {
    await waitFor(() =>
      expect(canvas.getByRole('switch', { name: 'Analyze new files and run daily reconciliation' })).toBeChecked(),
    )
    await expect(await canvas.findByRole('button', { name: /^Low disk.*Warn at/ })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /^Backup freshness.*Warn after/ })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull()
  },
}

/** The rows stand, unusable, until their values are there. */
export const LibraryHealthLoading: Story = {
  render: () => <HealthSettingsSection />,
  parameters: { msw: settingsMsw(http.get(api('/health/options'), neverResolve)) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('switch', { name: 'Analyze new files and run daily reconciliation' })).toBeDisabled()
    await expect(canvas.getByRole('button', { name: /^Low disk/ })).toBeDisabled()
  },
}

export const LibraryHealthEditShowsSave: Story = {
  render: () => (
    <AfterSignIn>
      <HealthSettingsSection />
    </AfterSignIn>
  ),
  play: async ({ canvas, userEvent }) => {
    const scan = await canvas.findByRole('button', { name: /^Daily scan/ })
    await waitFor(() => expect(scan).toBeEnabled())
    await userEvent.click(scan)
    const hour = await canvas.findByLabelText('Daily scan hour')
    await userEvent.clear(hour)
    await userEvent.type(hour, '5')
    await userEvent.tab()
    await expect(await canvas.findByText('Daily scan hour is not saved')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
  },
}

/** The switch saves without the hour that is typed and not saved. Save then sends the hour alone. */
export const LibraryHealthScanningSavesAtOnce: Story = {
  render: () => (
    <AfterSignIn>
      <HealthSettingsSection />
    </AfterSignIn>
  ),
  parameters: { msw: settingsMsw(...health.handlers) },
  beforeEach: () => health.reset(),
  play: async ({ canvas, userEvent }) => {
    const scan = await canvas.findByRole('button', { name: /^Daily scan/ })
    await waitFor(() => expect(scan).toBeEnabled())
    await userEvent.click(scan)
    const hour = await canvas.findByLabelText('Daily scan hour')
    await expect(hour).toHaveValue('22')
    await userEvent.clear(hour)
    await userEvent.type(hour, '5')
    await userEvent.tab()
    await userEvent.click(canvas.getByRole('switch', { name: 'Analyze new files and run daily reconciliation' }))
    await expectSaveAndUndo(health, { automaticScanning: true }, canvas, userEvent)
    await expect(canvas.getByText('Daily scan hour is not saved')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(health.sent[2]).toEqual({ ...health.seed, scanHour: 5 }))
  },
}
