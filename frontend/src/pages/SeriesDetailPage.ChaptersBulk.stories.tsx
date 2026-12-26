import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../.storybook/mocks/api'
import { chaptersFor, scenarios, seriesMsw } from '../../.storybook/mocks/series'
import { noteCounts, readerNotes } from '../../.storybook/mocks/notes'
import SeriesDetailPage from './SeriesDetailPage'
import { monoText } from '../../.storybook/monoText'

const at = (id: number, query = '') => ({ router: { path: '/series/:id', initialEntries: [`/series/${id}${query}`] } })
const body = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)

const meta = {
  title: 'Pages/SeriesDetailPage/ChaptersBulk',
  component: SeriesDetailPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at(1), msw: seriesMsw() },
} satisfies Meta<typeof SeriesDetailPage>

export default meta
type Story = StoryObj<typeof meta>

const filesGone = seriesMsw(
  http.get(api('/chapter'), () =>
    HttpResponse.json(chaptersFor(1, { ...scenarios[1].shape, fileMissing: Array.from({ length: 40 }, (_, i) => i + 1) })),
  ),
)

export const ChapterFilesMissing: Story = {
  parameters: { msw: filesGone, ...at(1, '?tab=chapters') },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText(/chapters have no file on disk/)).toBeVisible()
    await userEvent.click(await canvas.findByRole('radio', { name: /^File missing/ }))
    await waitFor(() => expect(canvas.getAllByText('File missing').length).toBeGreaterThan(5))
    await userEvent.click(canvas.getAllByRole('button', { name: 'Relink files' })[0])
    await expect(await body(canvasElement).findByRole('dialog')).toBeVisible()
  },
}

export const ChapterFilesMissingPhone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  parameters: { viewport: { defaultViewport: 'mobile1' }, msw: filesGone, ...at(1, '?tab=chapters') },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/chapters have no file on disk/)).toBeVisible()
  },
}

type PlayContext = Parameters<NonNullable<Story['play']>>[0]

const selectThreeChapters = async ({ canvas, userEvent }: PlayContext) => {
  await userEvent.click(await canvas.findByRole('button', { name: 'Select' }))
  const rows = await canvas.findAllByRole('row', { selected: false })
  for (const row of rows.slice(0, 3)) await userEvent.click(row)
  await expect(await canvas.findByText('3 selected')).toBeVisible()
}

export const SelectModeBulkBar: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async (ctx) => {
    await selectThreeChapters(ctx)
    await waitFor(() => expect(ctx.canvas.getByRole('button', { name: 'Download' })).toBeEnabled())
    await waitFor(() => expect(ctx.canvas.getByRole('button', { name: 'More' })).toBeEnabled())
    await expect(ctx.canvas.queryByRole('button', { name: 'Unlink' })).toBeNull()
  },
}

/** Every volume heading sticks right under the toolbar, also once the selection bar makes that taller. */
export const VolumeHeadingsStickUnderToolbar: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async (ctx) => {
    const { canvas, canvasElement } = ctx
    const head = () => canvasElement.querySelector<HTMLElement>('.series-detail-chapter-head')!
    const expectUnderToolbar = () =>
      waitFor(() => {
        const rows = [...canvasElement.querySelectorAll<HTMLElement>('tr.chapter-volume-row')]
        expect(rows.length).toBeGreaterThan(0)
        const offset = parseFloat(getComputedStyle(head()).top) || 0
        for (const row of rows) {
          expect(Math.abs(parseFloat(getComputedStyle(row).top) - offset - head().getBoundingClientRect().height)).toBeLessThan(0.3)
        }
      })
    await canvas.findByRole('button', { name: 'Select' })
    await expectUnderToolbar()
    const before = head().getBoundingClientRect().height
    await selectThreeChapters(ctx)
    await waitFor(() => expect(head().getBoundingClientRect().height).toBeGreaterThan(before))
    await expectUnderToolbar()
  },
}

export const SelectModeMoreMenu: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async (ctx) => {
    await selectThreeChapters(ctx)
    await ctx.userEvent.click(ctx.canvas.getByRole('button', { name: 'More' }))
    const page = body(ctx.canvasElement)
    await expect(await page.findByRole('menuitem', { name: "Don't want" })).toBeVisible()
    await expect(page.getByRole('menuitem', { name: 'Link to file' })).toBeVisible()
    await expect(page.getByRole('menuitem', { name: 'Unlink' })).toBeVisible()
  },
}

export const SelectModeDeleteMenu: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async (ctx) => {
    await selectThreeChapters(ctx)
    await ctx.userEvent.click(ctx.canvas.getByRole('button', { name: 'Delete' }))
    const page = body(ctx.canvasElement)
    await expect(await page.findByRole('menuitem', { name: 'Delete files' })).toBeVisible()
    await ctx.userEvent.click(page.getByRole('menuitem', { name: 'Remove chapters' }))
    const dialog = await page.findByRole('dialog', { name: 'Remove 3 chapters?' })
    await expect(dialog).toBeVisible()
    await expect(within(dialog).getByText('3 chapters')).toBeVisible()
    await expect(within(dialog).getByText("Everyone's read history goes too. This can't be undone.")).toBeVisible()
    await expect(within(dialog).getByRole('button', { name: 'Remove 3 chapters' })).toBeVisible()
    await ctx.userEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(page.queryByRole('dialog', { name: 'Remove 3 chapters?' })).toBeNull())
    // Cancel leaves the selection as it was.
    await expect(ctx.canvas.getByRole('button', { name: 'Delete' })).toBeVisible()
  },
}

export const SelectModePhone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  parameters: { viewport: { defaultViewport: 'mobile1' }, ...at(1, '?tab=chapters') },
  play: async (ctx) => {
    await selectThreeChapters(ctx)
    await ctx.userEvent.click(ctx.canvas.getByRole('button', { name: 'Actions' }))
    await expect(await body(ctx.canvasElement).findByRole('menuitem', { name: 'Download' })).toBeVisible()
  },
}

const withNoteCounts = seriesMsw(
  http.get(api('/series/:id/notes/counts'), () => HttpResponse.json(noteCounts)),
  http.get(api('/chapters/:id/notes'), () => HttpResponse.json(readerNotes)),
)

export const ChapterNotes: Story = {
  parameters: { ...at(1, '?tab=chapters'), msw: withNoteCounts },
  play: async ({ canvas, userEvent, canvasElement }) => {
    const name = /^Notes on .*Ch\. 2: 1 yours, 2 shared$/
    await userEvent.click(await canvas.findByRole('button', { name }))
    const docBody = within(canvasElement.ownerDocument.body)
    // Named after the count that opened it.
    await expect(await docBody.findByRole('dialog', { name })).toBeVisible()
    // Chapter 2 is read, so other people's shared notes show without folding.
    await expect(await docBody.findByText(/Best fight so far/)).toBeVisible()
    await expect(docBody.queryByText('Tap to show')).toBeNull()
  },
}

/** The delete confirmation sits outside the notes popover; clicking in it must not close the popover under it. */
export const ChapterNoteDeleteKeepsPopover: Story = {
  parameters: { ...at(1, '?tab=chapters'), msw: withNoteCounts },
  play: async ({ canvas, userEvent, canvasElement }) => {
    const name = /^Notes on .*Ch\. 2: 1 yours, 2 shared$/
    await userEvent.click(await canvas.findByRole('button', { name }))
    const docBody = within(canvasElement.ownerDocument.body)
    const popover = await docBody.findByRole('dialog', { name })
    await userEvent.click((await within(popover).findAllByRole('button', { name: 'Delete' }))[0])
    const confirm = await docBody.findByRole('dialog', { name: /^Delete this (note|reply)\?$/ })
    await userEvent.click(within(confirm).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(docBody.queryByRole('dialog', { name: /^Delete this (note|reply)\?$/ })).toBeNull())
    await expect(docBody.getByRole('dialog', { name })).toBeVisible()
  },
}

export const RemoveChaptersWarnsAboutNotes: Story = {
  parameters: { ...at(1, '?tab=chapters'), msw: withNoteCounts },
  play: async ({ canvas, userEvent, canvasElement }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Select' }))
    const row = (await canvas.findByRole('button', { name: /^Notes on .*Ch\. 3: 0 yours, 1 shared$/ })).closest('tr')!
    await userEvent.click(within(row).getAllByText(/Ch\.\s?3$/)[0])
    await userEvent.click(await canvas.findByRole('button', { name: 'Delete' }))
    const docBody = within(canvasElement.ownerDocument.body)
    await userEvent.click(await docBody.findByRole('menuitem', { name: 'Remove chapters' }))
    await expect(await docBody.findByText('1 note on them')).toBeVisible()
  },
}

export const FilesTab: Story = {
  parameters: at(1, '?tab=files'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(monoText(/Bonus booklet/))).toBeVisible()
  },
}
