import type { Meta, StoryObj } from '@storybook/react-vite'
import { useState } from 'react'
import { expect, fn, waitFor, within } from 'storybook/test'
import { useQueryClient } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { pageSvg } from '../../.storybook/mocks/imageSvg'
import { MarkChaptersModal } from './MarkChaptersModal'
import type { ChapterMarksDto, ChapterStartsSuggestion } from '../api/chapterMarks'

const titles = ['The Rooftop', 'Rain Check', 'A Shorter Way Home', 'What the Neighbour Heard', 'Last Train']
const marks = (pages: (number | null)[] = []): ChapterMarksDto => ({
  fileName: 'Quiet Pen Vol.2 (Volume).cbz',
  pageCount: 40,
  version: 'v1',
  pages: Array.from({ length: 40 }, (_, i) => String(i)),
  from: pages.length > 0 ? 'marked' : 'none',
  chapters: titles.map((title, i) => ({ id: i + 1, number: 11 + i, volume: 2, title, page: pages[i] ?? null })),
  marks: pages.length > 0 ? '-c1a2b3c4' : '',
})

const suggestion: ChapterStartsSuggestion = {
  from: 'contentsPage',
  contentsPage: 3,
  starts: [
    { chapter: 11, page: 5, confirmed: true },
    { chapter: 12, page: 12, confirmed: true },
    { chapter: 13, page: 18, confirmed: false },
    { chapter: 14, page: 25, confirmed: true },
  ],
}

const saved = fn()
const msw = (answer: ChapterMarksDto = marks(), found: ChapterStartsSuggestion = suggestion) => ({
  handlers: [
    http.get(api('/chapterfile/7/marks'), () => HttpResponse.json(answer)),
    http.get(api('/chapterfile/7/marks/thumb/:n'), ({ params }) =>
      new HttpResponse(pageSvg('7', String(params.n), () => 'Quiet Pen').body, { headers: { 'Content-Type': 'image/svg+xml' } }),
    ),
    http.get(api('/reader/file/7/page/:n'), ({ params }) =>
      new HttpResponse(pageSvg('7', String(params.n), () => 'Quiet Pen').body, { headers: { 'Content-Type': 'image/svg+xml' } }),
    ),
    http.post(api('/chapterfile/7/marks/suggest'), () => HttpResponse.json(found)),
    http.put(api('/chapterfile/7/marks'), async ({ request }) => {
      saved(await request.json())
      return new HttpResponse(null, { status: 204 })
    }),
  ],
})

const meta = {
  component: MarkChaptersModal,
  tags: ['ai-generated'],
  args: { file: { fileId: 7, fileName: 'Quiet Pen Vol.2 (Volume).cbz' }, onClose: fn() },
  parameters: { msw: msw() },
  beforeEach: () => {
    saved.mockClear()
  },
} satisfies Meta<typeof MarkChaptersModal>

export default meta
type Story = StoryObj<typeof meta>

const dialogOf = async (canvasElement: HTMLElement) =>
  within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Mark chapters' }))

/** Each click marks the active chapter and moves on to the next one without a start. */
export const PickPages: Story = {
  play: async ({ canvasElement, args, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await dialog.findByRole('button', { name: 'p. 5' }))
    await expect(dialog.getByRole('button', { name: 'p. 5, first page of Ch. 11' })).toBeVisible()
    await userEvent.click(dialog.getByRole('button', { name: 'p. 12' }))
    await expect(dialog.getByRole('button', { name: /^Ch. 13/, pressed: true })).toBeVisible()
    await expect(dialog.getByText('2 of 5 marked. The others open the whole file.')).toBeVisible()
    await userEvent.click(dialog.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
    await expect(saved).toHaveBeenCalledWith({ pageCount: 40, starts: [{ chapter: 11, page: 5 }, { chapter: 12, page: 12 }], marks: '' })
  },
}

const kept: { pages: (number | null)[] } = { pages: [] }

/** Opened again after a save, it starts from what was saved: there is nothing to save and nothing to lose. */
export const OpenedAgain: Story = {
  parameters: {
    msw: {
      handlers: [
        http.get(api('/chapterfile/7/marks'), () => HttpResponse.json(marks(kept.pages))),
        http.put(api('/chapterfile/7/marks'), async ({ request }) => {
          const { starts } = (await request.json()) as { starts: { chapter: number; page: number }[] }
          kept.pages = titles.map((_, i) => starts.find((s) => s.chapter === 11 + i)?.page ?? null)
          return new HttpResponse(null, { status: 204 })
        }),
        ...msw().handlers,
      ],
    },
  },
  beforeEach: () => {
    kept.pages = []
  },
  render: function Render(args) {
    const [file, setFile] = useState(args.file)
    return (
      <>
        <button type="button" onClick={() => setFile(args.file)}>
          Open again
        </button>
        <MarkChaptersModal file={file} onClose={() => setFile(null)} />
      </>
    )
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await dialog.findByRole('button', { name: 'p. 5' }))
    await userEvent.click(dialog.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(within(canvasElement.ownerDocument.body).queryByRole('dialog')).toBeNull())
    await userEvent.click(canvas.getByText('Open again'))
    const again = await dialogOf(canvasElement)
    await expect(await again.findByText('1 of 5 marked. The others open the whole file.')).toBeVisible()
    await expect(again.getByRole('button', { name: 'p. 5, first page of Ch. 11' })).toBeVisible()
    await expect(again.getByRole('button', { name: 'Save' })).toBeDisabled()
  },
}

const reads = fn()

/** Somebody else's save, fetched while this one is being edited, is not overwritten: the save still names the marks it started from. */
export const ChangedMeanwhile: Story = {
  parameters: {
    msw: {
      handlers: [
        http.get(api('/chapterfile/7/marks'), () => {
          reads()
          return HttpResponse.json(reads.mock.calls.length > 1 ? { ...marks([4]), marks: 'theirs' } : marks())
        }),
        ...msw().handlers,
      ],
    },
  },
  beforeEach: () => {
    reads.mockClear()
  },
  render: function Render(args) {
    const queryClient = useQueryClient()
    return (
      <>
        <button type="button" onClick={() => void queryClient.invalidateQueries()}>
          Fetch again
        </button>
        <MarkChaptersModal {...args} />
      </>
    )
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await dialog.findByRole('button', { name: 'p. 5' }))
    canvas.getByText('Fetch again').click()
    await waitFor(() => expect(reads).toHaveBeenCalledTimes(2))
    await new Promise((resolve) => setTimeout(resolve, 100))
    await userEvent.click(dialog.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(saved).toHaveBeenCalledWith({ pageCount: 40, starts: [{ chapter: 11, page: 5 }], marks: '' }))
  },
}

/** A start the page itself does not confirm asks for a look, and a click on the page settles it. */
export const Suggested: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await dialog.findByRole('button', { name: 'Suggest' }))
    await expect(await dialog.findByText(/^Check 1 chapter:/)).toBeVisible()
    await expect(dialog.getByText('Check')).toBeVisible()
    await userEvent.click(dialog.getByRole('button', { name: 'p. 18, first page of Ch. 13' }))
    await expect(dialog.queryByText('Check')).toBeNull()
    await expect(dialog.getByRole('button', { name: /^Ch. 15/, pressed: true })).toBeVisible()
  },
}

let answerSuggest: (() => void) | null = null

/** What is marked while Suggest is still reading stays as it was marked. */
export const MarkWhileSuggesting: Story = {
  parameters: {
    msw: {
      handlers: [
        http.post(api('/chapterfile/7/marks/suggest'), async () => {
          await new Promise<void>((resolve) => (answerSuggest = resolve))
          return HttpResponse.json(suggestion)
        }),
        ...msw().handlers,
      ],
    },
  },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    answerSuggest = null
    await userEvent.click(await dialog.findByRole('button', { name: 'Suggest' }))
    await userEvent.click(dialog.getByRole('button', { name: 'p. 7' }))
    await expect(dialog.getByRole('button', { name: 'p. 7, first page of Ch. 11' })).toBeVisible()
    await waitFor(() => expect(answerSuggest).not.toBeNull())
    answerSuggest!()
    await expect(await dialog.findByRole('button', { name: 'p. 12, first page of Ch. 12' })).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'p. 7, first page of Ch. 11' })).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'p. 5' })).toBeVisible()
  },
}

export const NothingToSuggest: Story = {
  parameters: { msw: msw(marks(), { from: 'none', contentsPage: null, starts: [] }) },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await dialog.findByRole('button', { name: 'Suggest' }))
    await expect(await dialog.findByText(/^No list of chapters found/)).toBeVisible()
  },
}

/** Clicking a chapter picks it, so the next page clicked moves its start. */
export const MoveAStart: Story = {
  parameters: { msw: msw(marks([5, 12, 18, 25, 32])) },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByText('Pick a chapter to move its start.')).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Save' })).toBeDisabled()
    await userEvent.click(dialog.getByRole('button', { name: /^Ch. 12/ }))
    await userEvent.click(dialog.getByRole('button', { name: 'p. 13' }))
    await expect(dialog.getByRole('button', { name: 'p. 13, first page of Ch. 12' })).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'p. 12' })).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Save' })).toBeEnabled()
  },
}

/** One page at nearly the size of the window: leaf with the arrow keys and mark from there. */
export const Enlarged: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await dialog.findByRole('button', { name: 'Enlarge p. 4' }))
    const viewer = within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'p. 4' }))
    await userEvent.keyboard('{ArrowRight}')
    await expect(await viewer.findByRole('img', { name: 'p. 5' })).toBeVisible()
    await userEvent.click(viewer.getByRole('button', { name: 'Start Ch. 11 here' }))
    await expect(await viewer.findByText('Ch. 11 starts here')).toBeVisible()
    await userEvent.click(viewer.getByRole('button', { name: 'Next page' }))
    await expect(await viewer.findByRole('button', { name: 'Start Ch. 12 here' })).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: { handlers: [http.get(api('/chapterfile/7/marks'), () => neverResolve())] } },
}

export const LoadFailed: Story = {
  parameters: { msw: { handlers: [http.get(api('/chapterfile/7/marks'), () => failWith(500))] } },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByText("Couldn't open this file")).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}
