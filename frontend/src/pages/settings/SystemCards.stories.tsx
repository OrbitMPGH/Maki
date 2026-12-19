import type { ComponentType } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { failApi, getFail, getHang, getJson, hoursAgo, postJson } from '../../../.storybook/mocks/api'
import * as d from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, clickBtn, dialogOf, isChecked, isDisabled, isEnabled, noRole, noText, openDialog, seeRole, seeText, textPlay,
  withAfterSignIn, withMaxWidth, type ClickUser, type Scope,
} from '../../../.storybook/storyHelpers'
import { BackupSection, HealthSettingsSection, ImageCacheSection, UpdatesSection } from './SystemCards'

const meta = {
  component: BackupSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(860)],
} satisfies Meta<typeof BackupSection>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const make = (Comp?: ComponentType) => (fn: (ctx: PlayCtx) => Promise<unknown>, ...h: HttpHandler[]): Story => ({
  ...(Comp ? { render: () => <Comp /> } : {}),
  ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}),
  play: async (ctx) => { await fn(ctx) },
})
async function visibleDialog(el?: HTMLElement, name?: string | RegExp) {
  const dlg = await bodyOf(el).findByRole('dialog', name !== undefined ? { name } : undefined)
  await waitFor(() => expect(dlg).toBeVisible())
  return within(dlg)
}
async function openDeleteConfirm(c: Scope, u: ClickUser) {
  const list = await openDialog(c, u, /^All backups/, 'Backups')
  await u.click((await list.findAllByRole('button', { name: 'Delete backup' }))[0])
  return dialogOf(/^Delete maki-.*\?$/)
}
async function openRestoreFirst(c: Scope, el: HTMLElement, u: ClickUser) {
  await u.click((await c.findAllByRole('button', { name: 'Restore' }))[0])
  return visibleDialog(el)
}

const backups = make()
export const Backups = backups(async ({ canvas, userEvent }) => {
  await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Restore' })).toHaveLength(1))
  await isChecked(canvas, 'switch', /^Back up on a schedule/)
  const list = await openDialog(canvas, userEvent, 'All backups (3)', 'Backups')
  await waitFor(() => expect(list.getAllByRole('button', { name: 'Restore' })).toHaveLength(3))
  await waitFor(() => expect(list.getAllByText('Scheduled')).toHaveLength(2))
  await seeText(list, 'Manual')
})
export const NoBackupsYet = backups(async ({ canvas }) => {
  await seeRole(canvas, 'button', 'Back up now')
  await noRole(canvas, 'table')
  await seeText(canvas, 'No backups yet')
}, getJson('/system/backups', []))
export const BackupsLoading = backups(async ({ canvasElement, canvas }) => {
  await waitFor(() => expect(canvasElement.querySelector('[aria-busy] .mantine-Skeleton-root')).not.toBeNull())
  await noText(canvas, 'No backups yet')
  await seeRole(canvas, 'button', 'Back up now')
}, getHang('/system/backups'))
export const BackupsFailed = backups(async ({ canvas }) => {
  await seeText(canvas, "Couldn't load backups")
  await seeRole(canvas, 'button', 'Retry')
}, getFail('/system/backups'))
export const BackUpNow = backups(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Back up now')
  await seeText(bodyOf(), 'Backup created')
})
export const RestoreConfirm = backups(async ({ canvas, canvasElement, userEvent }) => {
  const dlg = await openRestoreFirst(canvas, canvasElement, userEvent)
  await seeRole(dlg, 'button', 'Restore & restart')
  await clickBtn(dlg, userEvent, 'Restore & restart')
  await seeText(bodyOf(), 'Restore staged')
})
export const RestoreFromUploadedFile = backups(async ({ canvas, canvasElement, userEvent }) => {
  await canvas.findByRole('button', { name: 'Restore from file…' })
  await userEvent.upload(canvasElement.querySelector<HTMLInputElement>('input[type="file"]')!, new File(['zip'], 'maki-from-laptop.zip', { type: 'application/zip' }))
  await seeRole(await visibleDialog(canvasElement), 'heading', 'Restore maki-from-laptop.zip?')
})
export const RestoreRefused = backups(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(await openRestoreFirst(canvas, canvasElement, userEvent), userEvent, 'Restore & restart')
  await seeText(bodyOf(), 'This backup was made by a newer version of Maki.')
}, failApi('post', '/system/backups/:name/restore', 409, 'This backup was made by a newer version of Maki.'))
export const EscapeClosesOnlyTheConfirm = backups(async ({ canvas, userEvent }) => {
  await openDeleteConfirm(canvas, userEvent)
  await userEvent.keyboard('{Escape}')
  await waitFor(() => expect(bodyOf().queryByRole('dialog', { name: /^Delete maki-.*\?$/ })).toBeNull())
  await seeRole(bodyOf(), 'dialog', 'Backups')
})
export const DeleteBackupConfirm = backups(async ({ canvas, userEvent }) =>
  seeRole(await openDeleteConfirm(canvas, userEvent), 'button', 'Delete backup'),
)
export const ScheduleOff = backups(async ({ canvas, userEvent }) => {
  const toggle = await canvas.findByRole('switch', { name: /^Back up on a schedule/ })
  await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Backups to keep' })).toHaveValue('7'))
  await waitFor(() => expect(toggle).not.toBeChecked())
  await userEvent.click(toggle)
  await seeText(canvas, 'Unsaved')
}, getJson('/settings/backup', { ...d.backupSettings, scheduled: false }))

const updates = make(UpdatesSection)
const updAvail = (patch: Partial<typeof d.updateStatusAvailable> = {}) => getJson('/system/update', { ...d.updateStatusAvailable, ...patch })
const updCur = (patch: Partial<typeof d.updateStatusCurrent> = {}) => getJson('/system/update', { ...d.updateStatusCurrent, ...patch })

export const UpToDate = updates(async ({ canvas }) => {
  await seeText(canvas, /Up to date, last checked/)
  await isChecked(canvas, 'switch', /^Check for updates/)
})
export const UpdateAvailableWithNotes = updates(async ({ canvas, userEvent }) => {
  await seeText(canvas, 'Update available: 0.33.0')
  await clickBtn(canvas, userEvent, /What's new in 0.33.0/)
  const dlg = await visibleDialog(undefined, /What's new in Maki 0.33.0/)
  await seeText(dlg, 'Offline reading keeps your place', 'Faster')
  await expect(dlg.getByRole('link', { name: '#42' })).toHaveAttribute('href', expect.stringContaining('/issues/42'))
}, updAvail())
export const DesktopUpdateDownloading = updates(async ({ canvas }) => {
  await seeText(canvas, 'Downloading the update in the background.')
  await isDisabled(canvas, 'button', 'Restart to update')
}, updAvail({ isDocker: false, runtime: 'desktop' }))
export const DesktopUpdateReady = updates(async ({ canvas, userEvent }) => {
  await seeText(canvas, /Maki downloads updates in the background/)
  await isEnabled(canvas, 'button', 'Restart to update')
  await clickBtn(canvas, userEvent, 'Restart to update')
  await seeText(bodyOf(), /Installing the update/)
}, updAvail({ isDocker: false, runtime: 'desktop', updateReady: true }))
export const DevBuild = updates(async ({ canvas }) => {
  await seeText(canvas, 'Unofficial build, update checks are skipped.')
  await isDisabled(canvas, 'button', 'Check now')
}, updCur({ isDevBuild: true, isDocker: false, checkedAt: null }))
export const NeverChecked = updates(async ({ canvas }) => {
  await seeText(canvas, 'Not checked yet')
  await isChecked(canvas, 'switch', /^Check for updates/, false)
}, updCur({ checkedAt: null }), getJson('/settings/updates', { ...d.updateSettings, checkForUpdates: false }))
export const CheckNowFindsNothing = updates(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Check now')
  await seeText(bodyOf(), 'Already up to date')
})
export const CheckNowFindsRelease = updates(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Check now')
  await seeText(bodyOf(), 'Maki 0.33.0 is available')
}, postJson('/settings/updates/check', d.updateStatusAvailable))

const cache = make(ImageCacheSection)
const cachePatch = (status: Partial<typeof d.imageCache.status>, usage?: Partial<typeof d.imageCache.usage>) =>
  getJson('/system/image-cache', { ...d.imageCache, ...(usage ? { usage: { ...d.imageCache.usage, ...usage } } : {}), status: { ...d.imageCache.status, ...status } })

export const ImageCacheIdle = cache(textPlay('Posters', /2 of 98 series have no usable poster/, /0 posters downloaded/))
export const ImageCacheEverythingPresent = cache(textPlay(/every series has one/, 'Not run yet'), cachePatch({ finishedAt: null }, { coversMissing: 0 }))
export const ImageCacheRunning = cache(async ({ canvas }) => {
  await seeText(canvas, 'Rebuilding posters, 31 of 98')
  await isDisabled(canvas, 'button', 'Rebuild missing')
  await seeRole(canvas, 'progressbar')
}, cachePatch({ running: true, phase: 'covers', processed: 31, total: 98, startedAt: hoursAgo(0.1), finishedAt: null }))
export const ImageCacheLastRunFailed = cache(
  textPlay('The metadata service rate limited the run.'),
  cachePatch({ lastError: 'The metadata service rate limited the run.' }),
)
export const ImageCacheRebuildAllConfirm = cache(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Rebuild all')
  const dlg = await visibleDialog(canvasElement)
  await seeText(dlg, /This re-downloads the poster for all 98 series/)
  await clickBtn(dlg, userEvent, 'Rebuild all')
  await seeText(bodyOf(), 'Rebuilding image cache')
})

const health = (fn: (ctx: PlayCtx) => Promise<unknown>): Story => ({
  render: () => <HealthSettingsSection />,
  decorators: [withAfterSignIn],
  play: async (ctx) => { await fn(ctx) },
})
export const LibraryHealth = health(async ({ canvas }) => {
  await isChecked(canvas, 'switch', 'Analyze new files and run daily reconciliation')
  await seeRole(canvas, 'button', /^Low disk.*Warn at/)
  await seeRole(canvas, 'button', /^Backup freshness.*Warn after/)
  await noRole(canvas, 'button', 'Save')
})
export const LibraryHealthEditShowsSave = health(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, /^Daily scan/)
  const hour = await canvas.findByLabelText('Daily scan hour')
  await userEvent.clear(hour)
  await userEvent.type(hour, '5')
  await userEvent.tab()
  await clickBtn(canvas, userEvent, 'Save')
  await seeText(bodyOf(), 'Saved')
  await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
})
