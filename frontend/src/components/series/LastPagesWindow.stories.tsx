import { useState } from 'react'
import { useLocation } from 'react-router-dom'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import type { LastPageDto, LastPagesDto } from '../../api/reader'
import { LastPagesWindow } from './LastPagesWindow'

// Chapters 7701 and 7702 are drawn as tall strip slices by the Storybook image mocks.
const slices = (chapterId: number, label: string, pages: number[], here?: number): LastPageDto[] =>
  pages.map((page) => ({ chapterId, chapterLabel: label, page, here: page === here }))

const midChapter: LastPagesDto = {
  chapterId: 7702,
  chapterLabel: 'Ch.11',
  page: 6,
  pageCount: 40,
  finished: false,
  contentRating: 'safe',
  pages: slices(7702, 'Ch.11', [6, 5, 4, 3, 2], 6),
  offset: 0.4,
  strip: true,
}

const acrossBreak: LastPagesDto = {
  ...midChapter,
  page: 1,
  pages: [...slices(7702, 'Ch.11', [1, 0], 1), ...slices(7701, 'Ch.10', [39, 38, 37])],
  offset: 0.55,
}

// Ch. 11 opens with two credit pages and a banner fused into the top of page 3; Ch. 10 ends with two
// credit pages and a banner under the art of page 38. The server left the credit pages out.
const creditsLeftOut: LastPagesDto = {
  ...midChapter,
  page: 4,
  pages: [
    ...slices(7702, 'Ch.11', [4, 3], 4),
    { chapterId: 7702, chapterLabel: 'Ch.11', page: 2, here: false, first: true, clipTop: 0.3 },
    { chapterId: 7701, chapterLabel: 'Ch.10', page: 37, here: false, clipBottom: 0.25 },
    ...slices(7701, 'Ch.10', [36]),
  ],
  offset: 0.5,
}

function LocationProbe() {
  const { pathname, search } = useLocation()
  return <output data-testid="location">{pathname + search}</output>
}

const meta = {
  component: LastPagesWindow,
  tags: ['ai-generated'],
  args: { data: midChapter, rating: null, seriesId: 1 },
  parameters: { layout: 'padded' },
  render: (args) => (
    <>
      <LastPagesWindow {...args} />
      <LocationProbe />
    </>
  ),
} satisfies Meta<typeof LastPagesWindow>

export default meta
type Story = StoryObj<typeof meta>

/** Opens scrolled so where you stopped sits near the bottom; Enter resumes there, offset and all. */
export const MidChapter: Story = {
  play: async ({ canvas, userEvent }) => {
    const win = await canvas.findByRole('link', { name: 'Open Ch. 11 where you stopped' })
    await waitFor(() => expect(win.scrollTop).toBeGreaterThan(0))
    win.focus()
    await userEvent.keyboard('{Enter}')
    await expect(canvas.getByTestId('location')).toHaveTextContent('/read/7702')
  },
}

/** The end of Ch. 10 joins Ch. 11 at a dashed line; a click on an older slice opens the reader at it. */
export const AcrossChapterBreak: Story = {
  args: { data: acrossBreak, seriesId: 2 },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('Ch. 11')).toBeInTheDocument()
    const win = await canvas.findByRole('link', { name: 'Open Ch. 11 where you stopped' })
    await waitFor(() => expect(win.scrollTop).toBeGreaterThan(0))
    const older = canvasElement.querySelector<HTMLElement>('[data-chapter="7701"][data-page="39"] img')
    await userEvent.click(older!)
    await waitFor(() => expect(canvas.getByTestId('location')).toHaveTextContent('/read/7701?page=40'))
  },
}

/** A mature series: blurred, nothing to tab to, until Show; then the window takes focus. */
export const Mature: Story = {
  args: { rating: 'erotica', seriesId: 3, data: { ...midChapter, contentRating: 'erotica' } },
  render: function Render(args) {
    const [visit, setVisit] = useState(0)
    return (
      <>
        <LastPagesWindow key={visit} {...args} />
        <button type="button" onClick={() => setVisit((n) => n + 1)}>
          Come back
        </button>
      </>
    )
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const win = () => canvasElement.querySelector('.lp-win')
    await expect(win()).toHaveAttribute('tabindex', '-1')
    await userEvent.click(await canvas.findByRole('button', { name: /pages hidden/ }))
    await waitFor(() => expect(win()).toHaveFocus())
    await userEvent.click(canvas.getByRole('button', { name: 'Come back' }))
    await waitFor(() => expect(win()).toHaveAttribute('tabindex', '-1'))
  },
}

/**
 * Credit pages are left out: Ch. 11's break line sits on its first page shown, the banners fused into
 * the slices at either side of it are clipped off, and links keep the chapter's own page numbers.
 */
export const CreditPagesLeftOut: Story = {
  args: { data: creditsLeftOut, seriesId: 4 },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const slice = (chapter: number, page: number) =>
      canvasElement.querySelector<HTMLElement>(`[data-chapter="${chapter}"][data-page="${page}"]`)!
    await expect(slice(7702, 2).querySelector('.lp-cut')).not.toBeNull()
    // Ch. 10's slices load once the window is scrolled back to them.
    const win = await canvas.findByRole('link', { name: 'Open Ch. 11 where you stopped' })
    win.scrollTop = 0
    for (const [chapter, page, share] of [
      [7702, 2, 0.7],
      [7701, 37, 0.75],
    ] as const) {
      await waitFor(() => expect(slice(chapter, page)).toHaveAttribute('data-loaded'))
      const img = slice(chapter, page).querySelector('img')!
      const shown = slice(chapter, page).getBoundingClientRect().height
      await expect(Math.abs(shown - img.getBoundingClientRect().height * share)).toBeLessThan(2)
    }
    await userEvent.click(slice(7702, 2).querySelector('img')!)
    await expect(canvas.getByTestId('location')).toHaveTextContent('/read/7702?page=3')
  },
}
