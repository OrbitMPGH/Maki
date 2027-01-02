import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, daysAgo } from '../../../.storybook/mocks/api'
import type { ChapterDto } from '../../api/types'
import { deleteUserRecords, getOfflineChapter, mergeProgress, putOfflineChapter } from '../../pwa/db'
import { notifications } from '../../lib/toast'
import type { OfflineChapter } from '../../pwa/contract'
import { loadOfflineChapters, saveChaptersOffline } from '../../pwa/offlineChapters'
import { OfflineReadingSection } from './OfflineReadingSection'

const ME = 1
const MB = 1024 * 1024

const chapter = (id: number, seriesId: number, number: number): ChapterDto => ({
  id,
  seriesId,
  number,
  numberRaw: String(number),
  volume: null,
  title: null,
  isOneShot: false,
  language: 'en',
  releaseDate: daysAgo(number),
  wanted: true,
  hasFile: true,
  fileRemovedAt: null,
  fileAutoRemoved: false,
  fileMissing: false,
  fileDeleteDueAt: null,
  delistedAt: null,
  editedAt: null,
  filePath: null,
  fileSourceName: 'mangadex',
  fileReleaseName: null,
  fileVolume: null,
  fileQuality: null,
})

const chaptersBySeries: Record<number, ChapterDto[]> = {
  1: [chapter(1301, 1, 130), chapter(1311, 1, 131), chapter(1321, 1, 132)],
  3: [chapter(3041, 3, 41), chapter(3042, 3, 42)],
}

const saved = (chapterId: number, seriesId: number, patch: Partial<OfflineChapter> = {}): OfflineChapter => ({
  userId: ME,
  chapterId,
  seriesId,
  pageVersion: 'v1',
  pageCount: 24,
  bytes: 18 * MB,
  savedAt: daysAgo(1),
  reason: 'manual',
  state: 'saved',
  ...patch,
})

const records: OfflineChapter[] = [
  saved(1301, 1),
  saved(1311, 1, { reason: 'auto' }),
  saved(1321, 1, { state: 'stale' }),
  saved(3041, 3, { bytes: 22 * MB }),
  saved(3042, 3, { state: 'error', bytes: 0 }),
]

const chapterHandler = http.get(api('/chapter'), ({ request }) => {
  const seriesId = Number(new URL(request.url).searchParams.get('seriesId'))
  return HttpResponse.json(chaptersBySeries[seriesId] ?? [])
})

// The store lives in IndexedDB and a module-level snapshot, so a story seeds both and cleans up after.
const seed = (rows: OfflineChapter[]) => async () => {
  await deleteUserRecords(ME)
  for (const row of rows) await putOfflineChapter(row)
  await loadOfflineChapters(null)
  await loadOfflineChapters(ME)
  return async () => {
    await deleteUserRecords(ME)
    await loadOfflineChapters(null)
  }
}

const meta = {
  component: OfflineReadingSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw(chapterHandler) },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 820 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof OfflineReadingSection>

export default meta
type Story = StoryObj<typeof meta>

export const NothingSaved: Story = {
  beforeEach: seed([]),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Nothing is saved on this device yet/)).toBeVisible()
    await expect(await canvas.findByText('Storage on this device')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Clear' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Remove everything from this device' })).toBeNull()
  },
}

/** Read offline without saving anything: the positions still to send go only with everything else. */
export const NothingSavedButUnsentProgress: Story = {
  beforeEach: async () => {
    const reset = await seed([])()
    await mergeProgress({
      userId: ME, chapterId: 1301, seriesId: 1, pageIndex: 4, completed: false, seconds: 30, clientTime: daysAgo(0),
    })
    return reset
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Remove everything from this device' })).toBeVisible()
    await expect(canvas.queryByText(/Signing out keeps saved chapters/)).toBeNull()
  },
}

/** Kept on this device, and said beside the control like every other choice. */
export const KeepUpcomingChapters: Story = {
  beforeEach: seed([]),
  play: async ({ canvas, userEvent }) => {
    const keep = await canvas.findByRole('combobox', { name: 'Keep upcoming chapters' })
    await waitFor(() => expect(keep).toBeEnabled())
    await expect(keep).toHaveValue('Off')
    await userEvent.click(keep)
    await userEvent.click(await within(document.body).findByRole('option', { name: 'The next 3 unread chapters' }))
    await expect(await canvas.findByText('Saved')).toBeVisible()
    await waitFor(() => expect(keep).toHaveValue('The next 3 unread chapters'))
    await userEvent.click(canvas.getByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(keep).toHaveValue('Off'))
  },
}

export const WithSavedChapters: Story = {
  beforeEach: seed(records),
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('link', { name: 'Lanterns Over Kasumi' })).toHaveAttribute('href', '/series/1'))
    await expect(await canvas.findByText('Automatic')).toBeVisible()
    await expect(await canvas.findByText('Not saved')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Remove Lanterns Over Kasumi from this device' })).toBeVisible()
  },
}

export const RemoveEverythingConfirm: Story = {
  beforeEach: seed(records),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: 'Lanterns Over Kasumi' })
    await userEvent.click(await canvas.findByRole('button', { name: 'Remove everything from this device' }))
    const dialogElement = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await waitFor(() => expect(dialogElement).toBeVisible())
    const dialog = within(dialogElement)
    await expect(await dialog.findByText('Remove everything from this device?')).toBeVisible()
    await expect(dialog.getByText('Everything on the server')).toBeVisible()
    await expect(dialog.queryByText(/not sent yet/)).toBeNull()
    await userEvent.click(await dialog.findByRole('button', { name: 'Remove everything' }))
    await expect(await canvas.findByText(/Nothing is saved on this device yet/)).toBeVisible()
  },
}

/** Reading that has not reached the server yet is lost with the rest, so it comes first. */
export const RemoveEverythingUnsent: Story = {
  beforeEach: async () => {
    const reset = await seed(records)()
    await mergeProgress({
      userId: ME, chapterId: 1301, seriesId: 1, pageIndex: 4, completed: false, seconds: 30, clientTime: daysAgo(0),
    })
    return reset
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: 'Lanterns Over Kasumi' })
    await userEvent.click(await canvas.findByRole('button', { name: 'Remove everything from this device' }))
    const dialog = within(await within(canvasElement.ownerDocument.body).findByRole('dialog'))
    await expect(await dialog.findByText('1 reading position not sent yet')).toBeVisible()
    await expect(dialog.getByText('It is lost for good.')).toBeVisible()
  },
}

/** A whole series asks first: Cancel keeps its chapters, the counted button removes them. */
export const RemoveOneSeries: Story = {
  beforeEach: seed(records),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: 'Remove Lanterns Over Kasumi from this device' }))
    const dialog = await body.findByRole('dialog', { name: 'Remove Lanterns Over Kasumi from this device?' })
    await expect(within(dialog).getByText(/saved chapters, .+, leave this device and have to be saved again/)).toBeVisible()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Remove Lanterns Over Kasumi from this device?' })).toBeNull())
    await expect(canvas.getByRole('link', { name: 'Lanterns Over Kasumi' })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Remove Lanterns Over Kasumi from this device' }))
    const again = await body.findByRole('dialog', { name: 'Remove Lanterns Over Kasumi from this device?' })
    await userEvent.click(within(again).getByRole('button', { name: /^Remove \d+ chapters?$/ }))
    await waitFor(() => expect(canvas.queryByRole('link', { name: 'Lanterns Over Kasumi' })).toBeNull())
    await expect(await canvas.findByRole('link', { name: 'Iron Petal Academy' })).toBeVisible()
  },
}

const removeCh131 = /^Remove Ch\.? ?131 from this device$/

/**
 * One chapter goes at once and the toast offers Undo. Its pages stay until the toast goes, so Undo
 * brings it back saved, without a download, and an Automatic chapter stays Automatic.
 */
export const RemoveOneChapterUndo: Story = {
  beforeEach: seed(records),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: removeCh131 }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: removeCh131 })).toBeNull())
    await expect(body.queryByRole('dialog')).toBeNull()
    await expect(await getOfflineChapter(ME, 1311)).toMatchObject({ state: 'saved', reason: 'auto' })
    await expect(await body.findByText(/^Ch\.? ?131 removed from this device$/)).toBeVisible()
    await userEvent.click(await body.findByRole('button', { name: 'Undo' }))
    const back = await canvas.findByRole('button', { name: removeCh131 })
    const row = back.parentElement!.parentElement!
    await expect(within(row).getByText('Automatic')).toBeVisible()
    await expect(within(row).getByText('18 MB')).toBeVisible()
    await expect(within(row).queryByText(/^(Saving|Waiting)/)).toBeNull()
    await expect(await getOfflineChapter(ME, 1311)).toMatchObject({ state: 'saved', reason: 'auto' })
  },
}

/** Once the toast goes without Undo, the chapter leaves the device. */
export const RemoveOneChapterKeep: Story = {
  beforeEach: seed(records),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: removeCh131 }))
    await body.findByText(/^Ch\.? ?131 removed from this device$/)
    notifications.clean()
    await waitFor(async () => expect(await getOfflineChapter(ME, 1311)).toBeUndefined())
    await expect(canvas.queryByRole('button', { name: removeCh131 })).toBeNull()
  },
}

/** Saving the chapter again while its Undo toast is up calls the removal off, and the toast goes. */
export const SaveAgainDuringUndo: Story = {
  beforeEach: seed(records),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: removeCh131 }))
    const toast = /^Ch\.? ?131 removed from this device$/
    await body.findByText(toast)
    await saveChaptersOffline([{ chapterId: 1311, seriesId: 1 }])
    await expect(await canvas.findByRole('button', { name: removeCh131 })).toBeVisible()
    await waitFor(() => expect(body.queryByText(toast)).toBeNull())
    notifications.clean()
    await expect(await getOfflineChapter(ME, 1311)).toMatchObject({ state: 'saved' })
    await expect(canvas.getByRole('button', { name: removeCh131 })).toBeVisible()
  },
}

/** Closing or reloading the tab with the toast up removes the chapter, as the toast going would. */
export const PageHideCommitsRemoval: Story = {
  beforeEach: seed(records),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: removeCh131 }))
    const toast = /^Ch\.? ?131 removed from this device$/
    await body.findByText(toast)
    window.dispatchEvent(new PageTransitionEvent('pagehide'))
    await waitFor(async () => expect(await getOfflineChapter(ME, 1311)).toBeUndefined())
    await waitFor(() => expect(body.queryByText(toast)).toBeNull())
  },
}

export const KeepUpcomingChoices: Story = {
  beforeEach: seed([]),
  play: async ({ canvas, userEvent }) => {
    const keep = await canvas.findByLabelText('Keep upcoming chapters')
    // Disabled until the stored choice has been read.
    await waitFor(() => expect(keep).toBeEnabled())
    await userEvent.click(keep)
    await expect(await within(document.body).findByRole('option', { name: 'The next 3 unread chapters' })).toBeVisible()
  },
}
