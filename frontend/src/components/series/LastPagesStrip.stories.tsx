import { useEffect, useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import type { LastPagesDto } from '../../api/reader'
import { LastPageTiles } from './LastPagesStrip'
import { isMatureRating, useLastPagesOpen } from './heroViews'

const strip: LastPagesDto = {
  chapterId: 1132,
  chapterLabel: 'Ch.132',
  page: 4,
  pageCount: 24,
  finished: false,
  contentRating: 'erotica',
  pages: [4, 3, 2].map((page, i) => ({ chapterId: 1132, chapterLabel: 'Ch.132', page, here: i === 0 })),
  offset: 0,
  strip: false,
}

const meta = {
  component: LastPageTiles,
  tags: ['ai-generated'],
  args: { data: strip, rating: null, scroll: true, seriesId: 1 },
  parameters: { layout: 'padded' },
} satisfies Meta<typeof LastPageTiles>

export default meta
type Story = StoryObj<typeof meta>

export const Tiles: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: 'Open Ch. 132 at page 5' })).toHaveAttribute('href', '/read/1132?page=5')
  },
}

/** The series page's open state, as `useLastPagesOpen` gives it, with the rating arriving late. */
function OpenState({ seriesId }: { seriesId: number }) {
  const [rating, setRating] = useState<string | null>(null)
  useEffect(() => {
    const timer = window.setTimeout(() => setRating('erotica'), 50)
    return () => window.clearTimeout(timer)
  }, [])
  const [open] = useLastPagesOpen(seriesId, isMatureRating(rating))
  return (
    <output data-testid="state">
      {rating ?? 'unrated'} {open ? 'open' : 'closed'}
    </output>
  )
}

/** A remembered "open" never opens a mature series, even when its rating lands after the first render. */
export const MatureStartsClosed: Story = {
  render: () => <OpenState seriesId={9301} />,
  beforeEach: () => {
    localStorage.setItem('hero-last-pages-9301', '1')
    return () => localStorage.removeItem('hero-last-pages-9301')
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByTestId('state')).toHaveTextContent('erotica closed'))
  },
}

/** Show reveals a mature series' pages for this visit only: coming back hides them again. */
export const RevealLastsOneVisit: Story = {
  args: { rating: 'erotica', seriesId: 9302 },
  render: function Render(args) {
    const [visit, setVisit] = useState(0)
    return (
      <>
        <LastPageTiles key={visit} {...args} />
        <button type="button" onClick={() => setVisit((n) => n + 1)}>
          Come back
        </button>
      </>
    )
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const tile = () => canvasElement.querySelector('a.pg')
    await userEvent.click(await canvas.findByRole('button', { name: /pages hidden/ }))
    await waitFor(() => expect(tile()).not.toHaveAttribute('tabindex', '-1'))
    await userEvent.click(canvas.getByRole('button', { name: 'Come back' }))
    await waitFor(() => expect(tile()).toHaveAttribute('tabindex', '-1'))
    await expect(canvas.getByRole('button', { name: /pages hidden/ })).toBeVisible()
  },
}
