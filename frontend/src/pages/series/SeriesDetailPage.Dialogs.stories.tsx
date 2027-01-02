import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import {
  archivedSeriesDto,
  hintedSeriesDto,
  seriesConversionRestorable,
  seriesDto,
  seriesMsw,
} from '../../../.storybook/mocks/series'
import { chaptersFor } from '../../../.storybook/mocks/series/fixtures'
import { deleteUserRecords, listOfflineChapters, putOfflineChapter } from '../../pwa/db'
import { loadOfflineChapters } from '../../pwa/offlineChapters'
import SeriesDetailPage from './SeriesDetailPage'

const at = (id: number, query = '') => ({ router: { path: '/series/:id', initialEntries: [`/series/${id}${query}`] } })
const body = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)

const meta = {
  title: 'Pages/SeriesDetailPage/Dialogs',
  component: SeriesDetailPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at(1), msw: seriesMsw() },
} satisfies Meta<typeof SeriesDetailPage>

export default meta
type Story = StoryObj<typeof meta>

export const Loading: Story = {
  parameters: {
    msw: seriesMsw(http.get(api('/series/:id'), () => neverResolve())),
  },
}

export const NotFound: Story = {
  parameters: at(999),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Series not found')).toBeVisible()
    await expect(await canvas.findByRole('link', { name: /back to library/i })).toBeVisible()
  },
}

/** Offline, and this device holds no copy of the series: not gone, just out of reach. */
export const OfflineNotSaved: Story = {
  parameters: {
    msw: seriesMsw(http.get(api('/series/:id'), () => failWith(503, 'Not available offline', 'offline.unavailable'))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 1, name: 'Not available offline' })).toBeVisible()
    await expect(canvas.queryByText('Series not found')).toBeNull()
  },
}

/** A server that fails says nothing about the series: it is not "not found". */
export const ServerError: Story = {
  parameters: {
    msw: seriesMsw(http.get(api('/series/:id'), () => failWith(500))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 1, name: "Couldn't load this series" })).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(canvas.getByRole('link', { name: 'Back to library' })).toBeVisible()
    await expect(canvas.queryByText('Series not found')).toBeNull()
  },
}

export const ChaptersFailedToLoad: Story = {
  parameters: {
    msw: seriesMsw(http.get(api('/chapter'), () => failWith(500))),
    ...at(1, '?tab=chapters'),
  },
}

export const NoChaptersYet: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id'), () =>
        HttpResponse.json(seriesDto(9, { wantedChapterCount: 0, knownChapterCount: 0, chapterFileCount: 0, readChapterCount: null })),
      ),
      http.get(api('/chapter'), () => HttpResponse.json([])),
      http.get(api('/reader/series/:id/progress'), () => HttpResponse.json([])),
    ),
    ...at(9, '?tab=chapters'),
  },
}

export const Reader: Story = {
  parameters: { auth: 'reader', ...at(1) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: /Lanterns Over Kasumi/ })).toBeVisible()
    await expect(await canvas.findByText('Synopsis')).toBeVisible()
    await expect(canvas.queryByRole('heading', { name: 'Sources' })).toBeNull()
  },
}

export const Phone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  parameters: { viewport: { defaultViewport: 'mobile1' }, ...at(1, '?tab=chapters') },
}

export const EditMetadataDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More actions' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Edit metadata' }))
    await waitFor(() => expect(body(canvasElement).getByRole('textbox', { name: /^title/i })).toHaveValue('Lanterns Over Kasumi'))
  },
}

export const MoveSeriesDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More actions' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Files' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Move to another root folder' }))
    await expect(await body(canvasElement).findByRole('dialog', { name: 'Move series' })).toBeVisible()
  },
}

export const RenameFilesDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More actions' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Files' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Rename files' }))
    await expect(await body(canvasElement).findByRole('dialog', { name: 'Rename files' })).toBeVisible()
  },
}

export const UndoConversionDialog: Story = {
  parameters: {
    msw: seriesMsw(http.get(api('/series/:id/pageconversion/history'), () => HttpResponse.json(seriesConversionRestorable))),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('heading', { name: /Lanterns Over Kasumi/ })
    await userEvent.click(await canvas.findByRole('button', { name: 'More actions' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Files' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Undo conversion...' }))
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Undo conversion' })
    await expect(await within(dialog).findByText(/48 files have their original in the trash/)).toBeVisible()
  },
}

export const UndoConversionAbsentWithoutRestorableFiles: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('heading', { name: /Lanterns Over Kasumi/ })
    await userEvent.click(await canvas.findByRole('button', { name: 'More actions' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Files' }))
    const menu = await body(canvasElement).findByRole('menu')
    await expect(await within(menu).findByRole('menuitem', { name: /Page conversion/ })).toBeVisible()
    await expect(within(menu).queryByRole('menuitem', { name: /Undo conversion/ })).toBeNull()
  },
}

export const RemoveSeriesDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More actions' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Remove from library' }))
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Remove Lanterns Over Kasumi?' })
    await expect(await within(dialog).findByText(/^\d+ files, [\d.]+ GB$/)).toBeVisible()
    await expect(within(dialog).getByRole('radio', { name: 'Keep' })).toBeChecked()
  },
}

export const SearchReleasesDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Search releases' }))
    await expect(await body(canvasElement).findByRole('dialog', { name: 'Search releases' })).toBeVisible()
  },
}

export const ReaderRequestsChapters: Story = {
  parameters: { auth: 'reader', ...at(3, '?tab=chapters') },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Request chapters' }))
    await expect(await body(canvasElement).findByRole('dialog', { name: /Request chapters of Iron Petal Academy/ })).toBeVisible()
  },
}

const ME = 1

// Every chapter of series 1 saved on this device as Automatic, in IndexedDB and the store's snapshot.
const seedOffline = async () => {
  await deleteUserRecords(ME)
  for (const c of chaptersFor(1)) {
    await putOfflineChapter({
      userId: ME,
      chapterId: c.id,
      seriesId: 1,
      pageVersion: 'v1',
      pageCount: 20,
      bytes: 12 * 1024 * 1024,
      savedAt: new Date().toISOString(),
      reason: 'auto',
      state: 'saved',
    })
  }
  await loadOfflineChapters(null)
  await loadOfflineChapters(ME)
  return async () => {
    await deleteUserRecords(ME)
    await loadOfflineChapters(null)
  }
}

/** Removing a whole saved series from the device menu asks first, as Offline reading does. */
export const RemoveOfflineCopiesAsksFirst: Story = {
  beforeEach: seedOffline,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = body(canvasElement)
    const openRemove = async () => {
      await userEvent.click(await canvas.findByRole('button', { name: 'More actions' }))
      await userEvent.click(await page.findByRole('menuitem', { name: 'This device' }))
      await userEvent.click(await page.findByRole('menuitem', { name: 'Remove offline copies' }))
      return page.findByRole('dialog', { name: 'Remove Lanterns Over Kasumi from this device?' })
    }
    const dialog = await openRemove()
    await expect(within(dialog).getByText(/saved chapters, .+, leave this device and have to be saved again/)).toBeVisible()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(page.queryByRole('dialog', { name: /from this device\?$/ })).toBeNull())
    await expect((await listOfflineChapters(ME)).length).toBeGreaterThan(0)
    const again = await openRemove()
    await userEvent.click(within(again).getByRole('button', { name: /^Remove \d+ chapters$/ }))
    await waitFor(async () => expect(await listOfflineChapters(ME)).toHaveLength(0))
  },
}

/** One chapter row removes at once with Undo, which brings it back still Automatic. */
export const RemoveOfflineChapterUndo: Story = {
  beforeEach: seedOffline,
  // Read to the end, so the table opens at its start, where the chapters have files.
  parameters: {
    ...at(1, '?tab=chapters'),
    msw: seriesMsw(http.get(api('/reader/series/:id/continue'), () => HttpResponse.json(null))),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = body(canvasElement)
    const [menu] = await canvas.findAllByRole('button', { name: /^More actions for / })
    const label = menu.getAttribute('aria-label')!.replace(/^More actions for /, '')
    await userEvent.click(menu)
    await userEvent.click(await page.findByRole('menuitem', { name: 'Remove from this device' }))
    await expect(await page.findByText(`${label} removed from this device`)).toBeVisible()
    await expect(page.queryByRole('dialog')).toBeNull()
    await userEvent.click(await page.findByRole('button', { name: 'Undo' }))
    await userEvent.click(await canvas.findByRole('button', { name: `More actions for ${label}` }))
    await expect(await page.findByRole('menuitem', { name: 'Remove from this device' })).toBeVisible()
    const saved = (await listOfflineChapters(ME)).filter((r) => r.reason === 'auto' && r.state === 'saved')
    await expect(saved).toHaveLength(chaptersFor(1).length)
  },
}

const filesStayed = { archivedAt: '2026-10-01T00:00:00Z', deleted: 0, failed: 3 }

export const ArchiveSaysWhichFilesStayed: Story = {
  parameters: {
    ...at(2),
    msw: seriesMsw(
      http.get(api('/series/:id'), () => HttpResponse.json(hintedSeriesDto(2))),
      http.post(api('/series/:id/archive'), () => HttpResponse.json(filesStayed)),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByText("You've finished this. Archive it?")
    await userEvent.click(await canvas.findByRole('button', { name: 'Archive' }))
    const dialog = await body(canvasElement).findByRole('dialog')
    await userEvent.click(await within(dialog).findByRole('radio', { name: 'Remove' }))
    await userEvent.click(within(dialog).getByRole('button', { name: /^Archive/ }))
    await expect(await body(canvasElement).findByText('Archived, but 3 files could not be removed')).toBeVisible()
  },
}

export const RemoveArchivedFilesSaysWhichStayed: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id'), () => HttpResponse.json(archivedSeriesDto(1))),
      http.post(api('/series/:id/archive/removefiles'), () => HttpResponse.json(filesStayed)),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Remove files' }))
    const dialog = await body(canvasElement).findByRole('dialog')
    await userEvent.click(within(dialog).getByRole('button', { name: /^Remove/ }))
    await expect(await body(canvasElement).findByText('3 files could not be removed')).toBeVisible()
    await expect(body(canvasElement).queryByText('Files removed')).toBeNull()
  },
}
