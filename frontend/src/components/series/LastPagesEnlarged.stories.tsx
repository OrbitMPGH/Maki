import { useRef, useState } from 'react'
import { useLocation } from 'react-router-dom'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { bodyOf, clickBtn, noRole, seeRole } from '../../../.storybook/storyHelpers'
import type { LastPageDto, LastPagesDto } from '../../api/reader'
import { LastPagesPanel, type SeriesLastPagesState } from './SeriesLastPages'

const slices = (chapterId: number, chapterLabel: string, pages: number[], here?: number): LastPageDto[] =>
  pages.map((page) => ({ chapterId, chapterLabel, page, here: page === here }))
const mangaPages: LastPagesDto = {
  chapterId: 1132, chapterLabel: 'Ch.132', page: 7, pageCount: 24, finished: false, contentRating: 'safe',
  pages: slices(1132, 'Ch.132', [7, 6, 5, 4, 3, 2, 1, 0], 7), offset: 0, strip: false,
}
const webtoonPages: LastPagesDto = {
  chapterId: 7702, chapterLabel: 'Ch.11', page: 1, pageCount: 40, finished: false, contentRating: 'safe',
  pages: [...slices(7702, 'Ch.11', [1, 0], 1), ...slices(7701, 'Ch.10', [39, 38, 37])], offset: 0.55, strip: true,
}

function PanelHost({ data, rating = null, seriesId = 1, next = null }: { data: LastPagesDto; rating?: string | null; seriesId?: number; next?: string | null }) {
  const [open, setOpen] = useState(true)
  const segment = useRef<HTMLButtonElement>(null)
  const state: SeriesLastPagesState = { data, available: true, open, toggle: setOpen, close: () => setOpen(false), hintDue: false, rating, segment, stripId: `last-pages-${seriesId}` }
  const { pathname, search } = useLocation()
  return (
    <div onKeyDown={(e) => { if (e.key === 'Escape' && !e.defaultPrevented) setOpen(false) }}>
      {open ? <LastPagesPanel state={state} seriesId={seriesId} next={next} /> : <output data-testid="closed">closed</output>}
      <output data-testid="location">{pathname + search}</output>
    </div>
  )
}

const meta = { component: PanelHost, tags: ['ai-generated'], args: { data: mangaPages, rating: null, seriesId: 1, next: null }, parameters: { layout: 'padded' } } satisfies Meta<typeof PanelHost>
export default meta
type Story = StoryObj<typeof meta>

export const PagedEnlarge: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement)
    const enlarge = await clickBtn(canvas, userEvent, 'Enlarge last pages')
    const dialog = await body.findByRole('dialog', { name: 'Last pages' })
    await waitFor(() => expect(dialog).toHaveAttribute('data-state', 'open'))
    const d = within(dialog)
    await expect(d.getByRole('link', { name: 'Open in reader' })).toHaveAttribute('href', '/read/1132')
    await expect(d.getByRole('link', { name: 'Open Ch. 132 at page 8' })).toHaveAttribute('href', '/read/1132?page=8')
    await expect(d.getByRole('img', { name: 'Ch. 132, page 8' })).toHaveAttribute('src', expect.stringContaining('/reader/chapter/1132/page/7'))
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Last pages' })).not.toBeInTheDocument())
    await expect(canvas.queryByTestId('closed')).not.toBeInTheDocument()
    await waitFor(() => expect(enlarge).toHaveFocus())
  },
}
export const WebtoonEnlarge: Story = {
  args: { data: webtoonPages, seriesId: 2 },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement)
    await clickBtn(canvas, userEvent, 'Enlarge last pages')
    const dialog = await body.findByRole('dialog', { name: 'Last pages' })
    const win = dialog.querySelector<HTMLElement>('.lpe-win')!
    const here = dialog.querySelector<HTMLElement>('.lp-here')!
    await waitFor(() => {
      expect(win.scrollTop).toBeGreaterThan(0)
      const [wr, hr] = [win.getBoundingClientRect(), here.getBoundingClientRect()]
      expect(hr.top).toBeGreaterThanOrEqual(wr.top)
      expect(hr.bottom).toBeLessThanOrEqual(wr.bottom)
    })
    await userEvent.click(dialog)
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Last pages' })).not.toBeInTheDocument())
  },
}
export const MatureHidesEnlargeUntilShown: Story = {
  args: { data: { ...mangaPages, contentRating: 'erotica' }, rating: 'erotica', seriesId: 3 },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await noRole(canvas, 'button', 'Enlarge last pages')
    await clickBtn(canvas, userEvent, /pages hidden/)
    await clickBtn(canvas, userEvent, 'Enlarge last pages')
    await seeRole(bodyOf(canvasElement), 'dialog', 'Last pages')
  },
}
