import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import type { DumpProgress, MetadataSettings } from '../api/hooks'
import { api, getHang, getJson, getRoutes } from '../../.storybook/mocks/api'
import { continueReading } from '../../.storybook/mocks/home'
import { downloadingDump, idleDump } from '../../.storybook/mocks/shell/wizard'
import { calledTimes, clickBtn, noRole, noText, seeRole, seeRoles, seeText } from '../../.storybook/storyHelpers'
import MetadataGatePage from './MetadataGatePage'

const missing: MetadataSettings = { dumpPresent: false, dumpSizeBytes: null, dumpRefreshedAt: null, dumpDownloadFailed: false }
const failedDump: DumpProgress = { ...idleDump, finishedAt: '2026-10-19T11:58:00Z', lastError: 'No space left on device' }
const refresh = fn()
const gate = (progress: DumpProgress) => [
  ...getRoutes({ '/settings/metadata': missing, '/settings/metadata/dump-progress': progress }),
  http.post(api('/settings/metadata/refresh'), () => { refresh(); return HttpResponse.json({ started: true, alreadyRunning: false }) }),
]
const readerStory = (play: Story['play'], ...extra: ReturnType<typeof getJson>[]): Story => ({
  parameters: { auth: 'reader', msw: [getJson('/settings/metadata', missing), ...extra] },
  play,
})
const adminRetry = (progress: DumpProgress, message: string, button: string): Story => ({
  parameters: { msw: gate(progress) },
  play: async ({ canvas, userEvent }) => { await seeText(canvas, message); await clickBtn(canvas, userEvent, button); await calledTimes(refresh, 1) },
})

const meta = {
  component: MetadataGatePage, tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', msw: gate(downloadingDump) },
  beforeEach: () => { refresh.mockClear() },
} satisfies Meta<typeof MetadataGatePage>
export default meta
type Story = StoryObj<typeof meta>

export const AdminDownloading: Story = {
  play: async ({ canvas }) => {
    await seeRole(canvas, 'heading', 'Getting the metadata database ready')
    await seeText(canvas, 'Downloading metadata database', /of 333 MB/)
    await noRole(canvas, 'button', 'Try again')
    await seeRoles(canvas, 'link', 'Open settings', 'Open health')
  },
}
export const AdminDownloadFailed = adminRetry(failedDump, 'The download failed: No space left on device', 'Try again')
export const AdminNotStarted = adminRetry(idleDump, 'The download has not started yet.', 'Start now')
export const ReaderWaiting = readerStory(async ({ canvas }) => {
  await seeText(canvas, 'The server is downloading it now. This page opens Maki by itself when it is done.')
  await noRole(canvas, 'button', 'Try again')
  await noText(canvas, 'Downloading metadata database')
  await noRole(canvas, 'link', 'Open settings')
  await seeRole(canvas, 'button', 'Sign out')
})
export const ReaderDownloadFailed: Story = {
  parameters: { auth: 'reader', msw: [getJson('/settings/metadata', { ...missing, dumpDownloadFailed: true })] },
  play: async ({ canvas }) => {
    await seeText(canvas, /The download failed\. Maki tries again by itself/)
    await noText(canvas, /The server is downloading it now/)
    await noRole(canvas, 'button', 'Try again')
  },
}
export const ReaderCanPickUpReading = readerStory(async ({ canvas }) => {
  const list = within(await canvas.findByRole('region', { name: 'Continue reading' }))
  const first = continueReading[0]
  await expect(await list.findByRole('link', { name: new RegExp(first.seriesTitle) })).toHaveAttribute('href', `/read/${first.chapterId}`)
  await waitFor(() => expect(list.getAllByRole('link')).toHaveLength(6))
})
export const NothingToResume = readerStory(async ({ canvas }) => {
  await seeText(canvas, /The server is downloading it now/)
  await waitFor(() => expect(canvas.queryByRole('region', { name: 'Continue reading' })).toBeNull())
}, getJson('/home/reading', { continueReading: [] }))
export const ReadingListLoading = readerStory(async ({ canvas }) => {
  const list = await canvas.findByRole('region', { name: 'Continue reading' })
  await expect(list).toHaveAttribute('aria-busy', 'true')
  await expect(list.querySelectorAll('.next-up-row')).toHaveLength(3)
}, getHang('/home/reading'))
export const ReadingListFailed = readerStory(async ({ canvas }) => {
  const alert = await canvas.findByRole('alert')
  await expect(alert).toHaveTextContent("Couldn't load your reading list")
  await expect(within(alert).getByRole('button', { name: 'Retry' })).toBeEnabled()
}, getJson('/home/reading', { code: 'internal' }, 500))
