import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, daysAgo } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { bodyOf, clickBtn, noRole, noText, openDialog, seeRole, seeText, textPlay, withMaxWidth } from '../../../.storybook/storyHelpers'
import type { ChapterDto } from '../../api/types'
import { notifications } from '../../lib/toast'
import type { OfflineChapter } from '../../pwa/contract'
import { deleteUserRecords, getOfflineChapter, putOfflineChapter } from '../../pwa/db'
import { loadOfflineChapters, saveChaptersOffline } from '../../pwa/offlineChapters'
import { OfflineReadingSection } from './OfflineReadingSection'

const ME = 1, MB = 1024 * 1024
const chapter = (id: number, seriesId: number, number: number): ChapterDto => ({
  id, seriesId, number, numberRaw: String(number), volume: null, title: null, isOneShot: false, language: 'en',
  releaseDate: daysAgo(number), wanted: true, hasFile: true, fileRemovedAt: null, fileAutoRemoved: false,
  fileMissing: false, fileDeleteDueAt: null, delistedAt: null, editedAt: null, filePath: null,
  fileSourceName: 'mangadex', fileReleaseName: null, fileVolume: null, fileQuality: null,
})
const chaptersBySeries: Record<number, ChapterDto[]> = {
  1: [chapter(1301, 1, 130), chapter(1311, 1, 131), chapter(1321, 1, 132)],
  3: [chapter(3041, 3, 41), chapter(3042, 3, 42)],
}
const saved = (chapterId: number, seriesId: number, patch: Partial<OfflineChapter> = {}): OfflineChapter => ({
  userId: ME, chapterId, seriesId, pageVersion: 'v1', pageCount: 24, bytes: 18 * MB,
  savedAt: daysAgo(1), reason: 'manual', state: 'saved', ...patch,
})
const records: OfflineChapter[] = [
  saved(1301, 1), saved(1311, 1, { reason: 'auto' }), saved(1321, 1, { state: 'stale' }),
  saved(3041, 3, { bytes: 22 * MB }), saved(3042, 3, { state: 'error', bytes: 0 }),
]
const chapterHandler = http.get(api('/chapter'), ({ request }) =>
  HttpResponse.json(chaptersBySeries[Number(new URL(request.url).searchParams.get('seriesId'))] ?? []),
)
const seed = (rows: OfflineChapter[]) => async () => {
  await deleteUserRecords(ME)
  for (const row of rows) await putOfflineChapter(row)
  await loadOfflineChapters(null)
  await loadOfflineChapters(ME)
  return async () => { await deleteUserRecords(ME); await loadOfflineChapters(null) }
}

const meta = {
  component: OfflineReadingSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw(chapterHandler) },
  decorators: [withMaxWidth(820)],
} satisfies Meta<typeof OfflineReadingSection>

export default meta
type Story = StoryObj<typeof meta>

const removeCh131 = /^Remove Ch\.? ?131 from this device$/
const toastRe = /^Removed Ch\.? ?131 of Lanterns Over Kasumi from this device\.$/
const seeded = (rows: OfflineChapter[], play: Story['play']): Story => ({ beforeEach: seed(rows), play })

export const NothingSaved = seeded([], textPlay(/Nothing is saved on this device yet/, 'Storage on this device'))
export const WithSavedChapters = seeded(records, async ({ canvas }) => {
  await waitFor(() => expect(canvas.getByRole('link', { name: 'Lanterns Over Kasumi' })).toHaveAttribute('href', '/series/1'))
  await seeText(canvas, 'Automatic', 'Not saved')
  await seeRole(canvas, 'button', 'Remove Lanterns Over Kasumi from this device')
})
export const RemoveEverythingConfirm = seeded(records, async ({ canvas, canvasElement, userEvent }) => {
  await canvas.findByRole('link', { name: 'Lanterns Over Kasumi' })
  const d = await openDialog(canvas, userEvent, 'Remove everything from this device', undefined, canvasElement)
  await seeText(d, 'Remove everything from this device?')
  await clickBtn(d, userEvent, 'Remove everything')
  await seeText(canvas, /Nothing is saved on this device yet/)
})
export const RemoveOneSeries = seeded(records, async ({ canvas, canvasElement, userEvent }) => {
  const body = bodyOf(canvasElement), trigger = 'Remove Lanterns Over Kasumi from this device', title = `${trigger}?`
  const d = await openDialog(canvas, userEvent, trigger, title, canvasElement)
  await seeText(d, /saved chapters, .+, leave this device and have to be saved again/)
  await clickBtn(d, userEvent, 'Cancel')
  await waitFor(() => expect(body.queryByRole('dialog', { name: title })).toBeNull())
  await seeRole(canvas, 'link', 'Lanterns Over Kasumi')
  await clickBtn(await openDialog(canvas, userEvent, trigger, title, canvasElement), userEvent, /^Remove \d+ chapters?$/)
  await waitFor(() => expect(canvas.queryByRole('link', { name: 'Lanterns Over Kasumi' })).toBeNull())
  await seeRole(canvas, 'link', 'Iron Petal Academy')
})
export const RemoveOneChapterUndo = seeded(records, async ({ canvas, canvasElement, userEvent }) => {
  const body = bodyOf(canvasElement)
  await clickBtn(canvas, userEvent, removeCh131)
  await waitFor(() => expect(canvas.queryByRole('button', { name: removeCh131 })).toBeNull())
  await noRole(body, 'dialog')
  await expect(await getOfflineChapter(ME, 1311)).toMatchObject({ state: 'saved', reason: 'auto' })
  await seeText(body, toastRe)
  await clickBtn(body, userEvent, 'Undo')
  const row = within((await canvas.findByRole('button', { name: removeCh131 })).parentElement!.parentElement!)
  await seeText(row, 'Automatic', '18 MB')
  await noText(row, /^(Saving|Waiting)/)
  await expect(await getOfflineChapter(ME, 1311)).toMatchObject({ state: 'saved', reason: 'auto' })
})
export const RemoveOneChapterKeep = seeded(records, async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, removeCh131)
  await bodyOf(canvasElement).findByText(toastRe)
  notifications.clean()
  await waitFor(async () => expect(await getOfflineChapter(ME, 1311)).toBeUndefined())
  await noRole(canvas, 'button', removeCh131)
})
export const SaveAgainDuringUndo = seeded(records, async ({ canvas, canvasElement, userEvent }) => {
  const body = bodyOf(canvasElement)
  await clickBtn(canvas, userEvent, removeCh131)
  await body.findByText(toastRe)
  await saveChaptersOffline([{ chapterId: 1311, seriesId: 1 }])
  await seeRole(canvas, 'button', removeCh131)
  await waitFor(() => expect(body.queryByText(toastRe)).toBeNull())
  notifications.clean()
  await expect(await getOfflineChapter(ME, 1311)).toMatchObject({ state: 'saved' })
  await seeRole(canvas, 'button', removeCh131)
})
export const PageHideCommitsRemoval = seeded(records, async ({ canvas, canvasElement, userEvent }) => {
  const body = bodyOf(canvasElement)
  await clickBtn(canvas, userEvent, removeCh131)
  await body.findByText(toastRe)
  window.dispatchEvent(new PageTransitionEvent('pagehide'))
  await waitFor(async () => expect(await getOfflineChapter(ME, 1311)).toBeUndefined())
  await waitFor(() => expect(body.queryByText(toastRe)).toBeNull())
})
export const KeepUpcomingChoices = seeded([], async ({ canvas, userEvent }) => {
  const keep = await canvas.findByLabelText('Keep upcoming chapters')
  await waitFor(() => expect(keep).toBeEnabled())
  await userEvent.click(keep)
  await seeRole(bodyOf(), 'option', 'The next 3 unread chapters')
})
