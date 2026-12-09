import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import {
  seriesConversionRestorable,
  seriesDto,
  seriesMsw,
} from '../../.storybook/mocks/series'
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

export const ServerError: Story = {
  parameters: {
    msw: seriesMsw(http.get(api('/series/:id'), () => failWith(500))),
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
    await expect(await body(canvasElement).findByRole('checkbox', { name: /also delete files/i })).toBeVisible()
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
