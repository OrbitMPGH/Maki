import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { getFail, getHang, getJson } from '../../.storybook/mocks/api'
import { seriesConversionRestorable, seriesDto, seriesMsw } from '../../.storybook/mocks/series'
import { chaptersFor } from '../../.storybook/mocks/series/fixtures'
import { bodyOf, clickBtn, clickRole, dialogOf, noRole, noText, phoneViewport, route, seeRole, seeText, type ClickUser, type Scope } from '../../.storybook/storyHelpers'
import { deleteUserRecords, listOfflineChapters, putOfflineChapter } from '../pwa/db'
import { loadOfflineChapters } from '../pwa/offlineChapters'
import SeriesDetailPage from './SeriesDetailPage'

const at = (id: number, query = '') => route('/series/:id', [`/series/${id}${query}`])
const msw = (...h: Parameters<typeof seriesMsw>) => ({ msw: seriesMsw(...h) })
const openMoreMenu = async (canvas: Scope, user: ClickUser, el: HTMLElement, ...items: string[]) => {
  await clickBtn(canvas, user, 'More actions')
  const page = bodyOf(el)
  for (const item of items) await clickRole(page, user, 'menuitem', item)
  return page
}
const moreMenuDialog = (items: string[], dialogName: string): Story => ({
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeRole(await openMoreMenu(canvas, userEvent, canvasElement, ...items), 'dialog', dialogName)
  },
})

const meta = {
  title: 'Pages/SeriesDetailPage/Dialogs',
  component: SeriesDetailPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at(1), msw: seriesMsw() },
} satisfies Meta<typeof SeriesDetailPage>

export default meta
type Story = StoryObj<typeof meta>

export const Loading: Story = { parameters: msw(getHang('/series/:id')) }
export const ServerError: Story = { parameters: msw(getFail('/series/:id')) }
export const ChaptersFailedToLoad: Story = { parameters: { ...msw(getFail('/chapter')), ...at(1, '?tab=chapters') } }
export const Phone: Story = { globals: phoneViewport.globals, parameters: { ...phoneViewport.parameters, ...at(1, '?tab=chapters') } }

export const NotFound: Story = {
  parameters: at(999),
  play: async ({ canvas }) => { await seeText(canvas, 'Series not found'); await seeRole(canvas, 'link', /back to library/i) },
}

export const OfflineNotSaved: Story = {
  parameters: msw(getFail('/series/:id', 503, 'Not available offline', 'offline.unavailable')),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 1, name: 'Not available offline' })).toBeVisible()
    await noText(canvas, 'Series not found')
  },
}

export const NoChaptersYet: Story = {
  parameters: {
    ...msw(
      getJson('/series/:id', seriesDto(9, { wantedChapterCount: 0, knownChapterCount: 0, chapterFileCount: 0, readChapterCount: null })),
      getJson('/chapter', []),
      getJson('/reader/series/:id/progress', []),
    ),
    ...at(9, '?tab=chapters'),
  },
}

export const Reader: Story = {
  parameters: { auth: 'reader', ...at(1) },
  play: async ({ canvas }) => {
    await seeRole(canvas, 'heading', /Lanterns Over Kasumi/)
    await seeText(canvas, 'Synopsis')
    await noRole(canvas, 'heading', 'Sources')
  },
}

export const EditMetadataDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = await openMoreMenu(canvas, userEvent, canvasElement, 'Edit metadata')
    await waitFor(() => expect(page.getByRole('textbox', { name: /^title/i })).toHaveValue('Lanterns Over Kasumi'))
  },
}

export const MoveSeriesDialog: Story = moreMenuDialog(['Files', 'Move to another root folder'], 'Move series')
export const RenameFilesDialog: Story = moreMenuDialog(['Files', 'Rename files'], 'Rename files')

export const UndoConversionDialog: Story = {
  parameters: msw(getJson('/series/:id/pageconversion/history', seriesConversionRestorable)),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('heading', { name: /Lanterns Over Kasumi/ })
    await openMoreMenu(canvas, userEvent, canvasElement, 'Files', 'Undo conversion...')
    await seeText(await dialogOf('Undo conversion', canvasElement), /48 files have their original in the trash/)
  },
}

export const UndoConversionAbsentWithoutRestorableFiles: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('heading', { name: /Lanterns Over Kasumi/ })
    const menu = within(await (await openMoreMenu(canvas, userEvent, canvasElement, 'Files')).findByRole('menu'))
    await seeRole(menu, 'menuitem', /Page conversion/)
    await noRole(menu, 'menuitem', /Undo conversion/)
  },
}

export const RemoveSeriesDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeRole(await openMoreMenu(canvas, userEvent, canvasElement, 'Remove from library'), 'checkbox', /also delete files/i)
  },
}

export const SearchReleasesDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Search releases')
    await seeRole(bodyOf(canvasElement), 'dialog', 'Search releases')
  },
}

export const ReaderRequestsChapters: Story = {
  parameters: { auth: 'reader', ...at(3, '?tab=chapters') },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Request chapters')
    await seeRole(bodyOf(canvasElement), 'dialog', /Request chapters of Iron Petal Academy/)
  },
}

const ME = 1
const seedOffline = async () => {
  await deleteUserRecords(ME)
  for (const c of chaptersFor(1)) {
    await putOfflineChapter({
      userId: ME, chapterId: c.id, seriesId: 1, pageVersion: 'v1', pageCount: 20, bytes: 12 * 1024 * 1024,
      savedAt: new Date().toISOString(), reason: 'auto', state: 'saved',
    })
  }
  await loadOfflineChapters(null)
  await loadOfflineChapters(ME)
  return async () => { await deleteUserRecords(ME); await loadOfflineChapters(null) }
}

export const RemoveOfflineCopiesAsksFirst: Story = {
  beforeEach: seedOffline,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = bodyOf(canvasElement)
    const openRemove = async () => {
      await openMoreMenu(canvas, userEvent, canvasElement, 'This device', 'Remove offline copies')
      return dialogOf('Remove Lanterns Over Kasumi from this device?', canvasElement)
    }
    const dialog = await openRemove()
    await expect(dialog.getByText(/saved chapters, .+, leave this device and have to be saved again/)).toBeVisible()
    await clickBtn(dialog, userEvent, 'Cancel')
    await waitFor(() => expect(page.queryByRole('dialog', { name: /from this device\?$/ })).toBeNull())
    await expect((await listOfflineChapters(ME)).length).toBeGreaterThan(0)
    await clickBtn(await openRemove(), userEvent, /^Remove \d+ chapters$/)
    await waitFor(async () => expect(await listOfflineChapters(ME)).toHaveLength(0))
  },
}

export const RemoveOfflineChapterUndo: Story = {
  beforeEach: seedOffline,
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = bodyOf(canvasElement)
    const [menu] = await canvas.findAllByRole('button', { name: /^More actions for / })
    const label = menu.getAttribute('aria-label')!.replace(/^More actions for /, '')
    await userEvent.click(menu)
    await clickRole(page, userEvent, 'menuitem', 'Remove from this device')
    await seeText(page, `Removed ${label} of Lanterns Over Kasumi from this device.`)
    await noRole(page, 'dialog')
    await clickBtn(page, userEvent, 'Undo')
    await clickBtn(canvas, userEvent, `More actions for ${label}`)
    await seeRole(page, 'menuitem', 'Remove from this device')
    await expect((await listOfflineChapters(ME)).filter((r) => r.reason === 'auto' && r.state === 'saved')).toHaveLength(chaptersFor(1).length)
  },
}
