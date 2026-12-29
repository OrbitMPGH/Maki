import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { chaptersFor, progressFor, scenarios, seriesMsw } from '../../../.storybook/mocks/series'
import { noteCounts, readerNotes } from '../../../.storybook/mocks/notes'
import SeriesDetailPage from './SeriesDetailPage'
import { monoText } from '../../../.storybook/monoText'
import { expectPicked, pressInBar, selectionBar } from '../../../.storybook/selectionBar'

const at = (id: number, query = '') => ({ router: { path: '/series/:id', initialEntries: [`/series/${id}${query}`] } })
const body = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)

/** Read to the end, so the table opens at its start. */
const fromTheStart = http.get(api('/reader/series/:id/continue'), () => HttpResponse.json(null))

const meta = {
  title: 'Pages/SeriesDetailPage/ChaptersBulk',
  component: SeriesDetailPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at(1), msw: seriesMsw(fromTheStart) },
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
    await userEvent.click(await canvas.findByRole('button', { name: 'Show' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitemradio', { name: /^File missing/ }))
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

const selectThreeChapters = async ({ canvas, canvasElement, userEvent }: PlayContext) => {
  await userEvent.click(await canvas.findByRole('button', { name: 'Select' }))
  // A phone shows two at first, and the ones below mount a moment later.
  const rows = await waitFor(() => {
    const found = canvas.getAllByRole('row', { selected: false })
    expect(found.length).toBeGreaterThan(2)
    return found
  })
  for (const row of rows.slice(0, 3)) await userEvent.click(row)
  await expectPicked(canvasElement, '3 selected')
}

export const SelectModeBulkBar: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async (ctx) => {
    await selectThreeChapters(ctx)
    const bar = within(await selectionBar(ctx.canvasElement))
    await expect(bar.getByRole('button', { name: 'Download' })).not.toHaveAttribute('aria-disabled')
    await expect(bar.getByRole('button', { name: 'More actions' })).toBeEnabled()
    await expect(bar.queryByRole('button', { name: 'Unlink' })).toBeNull()
  },
}

/** Every volume heading sticks right under the toolbar, and selecting moves neither. */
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
    await waitFor(() => expect(head().getBoundingClientRect().height).toBeCloseTo(before, 0))
    await expectUnderToolbar()
  },
}

export const SelectModeMoreMenu: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async (ctx) => {
    await selectThreeChapters(ctx)
    await ctx.userEvent.click(within(await selectionBar(ctx.canvasElement)).getByRole('button', { name: 'More actions' }))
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
    await pressInBar(ctx.canvasElement, ctx.userEvent, 'Remove')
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
    await expectPicked(ctx.canvasElement, '3 selected')
  },
}

export const SelectModePhone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  parameters: { viewport: { defaultViewport: 'mobile1' }, ...at(1, '?tab=chapters') },
  play: async (ctx) => {
    await selectThreeChapters(ctx)
    const bar = await selectionBar(ctx.canvasElement)
    // Flat across the bottom edge, with nothing pushed out of it.
    const box = bar.getBoundingClientRect()
    await expect(box.left).toBe(0)
    await expect(Math.round(box.right)).toBe(window.innerWidth)
    await expect(bar.scrollWidth).toBeLessThanOrEqual(bar.clientWidth)
    // At this width every action is in the menu, the ones that lead the bar first.
    await expect(within(bar).queryByRole('button', { name: 'Download' })).toBeNull()
    await ctx.userEvent.click(within(bar).getByRole('button', { name: 'More actions' }))
    await expect(await body(ctx.canvasElement).findByRole('menuitem', { name: 'Download' })).toBeVisible()
    await expect(body(ctx.canvasElement).getByRole('menuitem', { name: 'Unlink' })).toBeVisible()
  },
}

const onRemoveChapters = fn()

/** Scrolling away hides nothing. A filter does, and then the bar and the window say so. */
export const PicksStayThroughScrollingAndFilters: Story = {
  parameters: {
    ...at(1, '?tab=chapters'),
    msw: seriesMsw(
      fromTheStart,
      http.delete(api('/chapter'), async ({ request }) => {
        const ids = (await request.json()) as number[]
        onRemoveChapters(ids)
        return HttpResponse.json({ deleted: ids.length })
      }),
    ),
  },
  beforeEach: () => {
    onRemoveChapters.mockClear()
  },
  play: async (ctx) => {
    const { canvas, canvasElement, userEvent } = ctx
    // Oldest first, so the first three have a file and Not downloaded hides them.
    await expect((await canvas.findAllByText(/Ch\.\s?1$/))[0]).toBeVisible()
    await selectThreeChapters(ctx)
    canvas.getByRole('slider', { name: 'Chapters' }).focus()
    await userEvent.keyboard('{End}')
    await waitFor(() => expect(canvas.queryByText(/Ch\.\s?1$/)).toBeNull())
    await expectPicked(canvasElement, '3 selected')
    await userEvent.click(canvas.getByRole('button', { name: 'Show' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitemradio', { name: /^Not downloaded/ }))
    await expectPicked(canvasElement, '3 selected, 3 hidden')
    const bar = within(await selectionBar(canvasElement))
    await userEvent.click(bar.getByRole('button', { name: '3 hidden' }))
    await waitFor(() => expect(canvas.getAllByRole('row', { selected: true })).toHaveLength(3))
    await userEvent.click(bar.getByRole('button', { name: '3 hidden' }))
    await waitFor(() => expect(canvas.queryAllByRole('row', { selected: true })).toHaveLength(0))
    await pressInBar(canvasElement, userEvent, 'Remove')
    const page = body(canvasElement)
    await userEvent.click(await page.findByRole('menuitem', { name: 'Remove chapters' }))
    const dialog = await page.findByRole('dialog', { name: 'Remove 3 chapters?' })
    await expect(within(dialog).getByText('3 of them are hidden by the filter')).toBeVisible()
    await expect(within(dialog).getByText(/Ch\. 1, .*Ch\. 2, .*Ch\. 3$/)).toBeVisible()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Remove 3 chapters' }))
    await waitFor(() => expect(onRemoveChapters).toHaveBeenCalledWith([1010, 1020, 1030]))
  },
}

const onRestoreMarks = fn()

/** Marking several chapters offers the way back, and that sends what the server said they were. */
export const MarkReadOffersUndo: Story = {
  parameters: {
    ...at(1, '?tab=chapters'),
    msw: seriesMsw(
      http.post(api('/reader/chapters/restore'), async ({ request }) => {
        onRestoreMarks(await request.json())
        return HttpResponse.json({ restored: 3 })
      }),
    ),
  },
  play: async (ctx) => {
    onRestoreMarks.mockClear()
    await selectThreeChapters(ctx)
    await pressInBar(ctx.canvasElement, ctx.userEvent, 'Mark read')
    await ctx.userEvent.click(await body(ctx.canvasElement).findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(onRestoreMarks).toHaveBeenCalledTimes(1))
    const { marks } = onRestoreMarks.mock.calls[0][0] as { marks: { row: unknown }[] }
    await expect(marks).toHaveLength(3)
  },
}

/** The number in the menu is exactly what is sent. */
export const MarkReadUpToHere: Story = {
  parameters: {
    ...at(1, '?tab=chapters'),
    msw: seriesMsw(
      fromTheStart,
      http.get(api('/reader/series/:id/progress'), () => HttpResponse.json(progressFor(1, chaptersFor(1, scenarios[1].shape), 2))),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = body(canvasElement)
    // Two are read, so five up to here leaves three.
    await userEvent.click(await canvas.findByRole('button', { name: 'More actions for Vol. 1 Ch. 5' }))
    const upTo = await page.findByRole('menuitem', { name: /^Mark read up to here/ })
    await expect(within(upTo).getByText('3 chapters')).toBeVisible()
    await userEvent.click(upTo)
    await expect(await page.findByRole('button', { name: 'Undo' })).toBeVisible()
    await expect(await page.findByText(/\b3 chapters\b/)).toBeVisible()
  },
}

const withNoteCounts = seriesMsw(
  fromTheStart,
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
    await pressInBar(canvasElement, userEvent, 'Remove')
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
