import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith } from '../../../.storybook/mocks/api'
import { catchUp, continueReading, notStarted, progressSummary } from '../../../.storybook/mocks/home'
import { heatmapDays } from '../../../.storybook/mocks/insights/stats'
import { ContinueHero } from './ContinueHero'
import { ReadingWeeks } from './ReadingWeeks'

const meta = {
  component: ContinueHero,
  tags: ['ai-generated'],
  args: { items: continueReading },
  parameters: { layout: 'padded' },
} satisfies Meta<typeof ContinueHero>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('heading', { level: 2, name: 'Lanterns Over Kasumi' })).toBeVisible()
    // The page is printed over the bar, and the bar is as long as it says.
    const { page, pageCount } = continueReading[0]
    await expect(canvas.getByText(`Page ${page + 1} of ${pageCount}`)).toBeVisible()
    const fill = canvasElement.querySelector<HTMLElement>('.continue-hero-bar > .progress-bar-fill')
    await expect(parseFloat(fill?.style.width ?? '')).toBeCloseTo(((page + 1) / pageCount) * 100, 3)
  },
}

export const NextUpStrip: Story = {
  play: async ({ canvas, canvasElement }) => {
    const heading = await canvas.findByRole('heading', { level: 2, name: 'Next up' })
    await expect(heading).toBeVisible()
    // Joined to the hero as its lower deck, not a rail of its own after it.
    await expect(canvasElement.querySelector('.continue-lead > .continue-tray')).toContainElement(heading)
    // The lead is the hero, so the strip holds everyone else and each poster opens the reader.
    await expect(canvas.queryByRole('link', { name: /Ashen Crown Regression/ })).not.toBeNull()
    await expect(canvas.getAllByRole('link', { name: /Lanterns Over Kasumi/ }).length).toBeGreaterThan(0)
  },
}

/** Quiet, at the far end of the heading: Continue above it is the filled one. */
export const WithCatchUp: Story = {
  args: { catchUp },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Catch up, 3 new/ })).toBeVisible()
  },
}

/** On a phone it stands on the heading's own line, over the filters. */
export const WithCatchUpOnAPhone: Story = {
  args: { catchUp },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas }) => {
    const button = await canvas.findByRole('button', { name: /^Catch up, 3 new/ })
    const heading = canvas.getByRole('heading', { level: 2, name: 'Next up' })
    const [a, b] = [button.getBoundingClientRect(), heading.getBoundingClientRect()]
    await expect(Math.abs(a.top + a.height / 2 - (b.top + b.height / 2))).toBeLessThan(4)
  },
}

export const WithCatchUpBeside: Story = {
  args: { catchUp, queue: 'beside' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Catch up, 3 new/ })).toBeVisible()
  },
}

export const SingleSeries: Story = {
  args: { items: continueReading.slice(0, 1) },
  play: async ({ canvas }) => {
    await expect(canvas.queryByRole('heading', { name: 'Next up' })).toBeNull()
  },
}

/** Without the strip there is no heading for it, so it joins the buttons. */
export const SingleSeriesWithCatchUp: Story = {
  args: { items: continueReading.slice(0, 1), catchUp },
  play: async ({ canvas, canvasElement }) => {
    const button = await canvas.findByRole('button', { name: /^Catch up, 3 new/ })
    await expect(canvasElement.querySelector('.continue-hero-actions')).toContainElement(button)
  },
}

export const NotStartedChapter: Story = {
  args: { items: notStarted },
  play: async ({ canvas }) => {
    await expect((await canvas.findAllByRole('link', { name: 'Start chapter' }))[0]).toBeVisible()
    // The label follows the card: nothing of this chapter is read yet, so it is not "continue".
    await expect(canvas.getByText('Next chapter')).toBeVisible()
    await expect(canvas.queryByText('Continue reading')).toBeNull()
  },
}

const daysAgo = (days: number) => new Date(Date.now() - days * 86_400_000).toISOString()

/** It came in after the last read, and only then is it called new. */
export const ChapterArrivedSince: Story = {
  args: { items: [{ ...notStarted[0], arrivedAt: daysAgo(1) }] },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('New chapter')).toBeVisible()
    // A bar here would read as being inside a chapter.
    await expect(canvasElement.querySelector('.continue-hero-bar')).toBeNull()
    await expect(canvas.getByRole('button', { name: /^Show reading map, \d+ chapters? left$/ })).toBeVisible()
  },
}

const leftBehind = continueReading.map((item, i) => (i < 5 ? item : { ...item, lastReadAt: daysAgo(35 + i) }))

/** The filters stand on the heading's line, and only Left a while can put what it shows on hold. */
export const NextUpFilters: Story = {
  args: { items: leftBehind },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const pick = (name: RegExp) => canvas.findByRole('button', { name })
    const cards = () => canvasElement.querySelectorAll('.continue-tray .discover-rail-item')
    await expect(await pick(/^All 7$/)).toHaveAttribute('aria-pressed', 'true')
    await userEvent.click(await pick(/^Nearly caught up 4$/))
    await expect([...cards()].map((card) => card.querySelector('.cover-new')?.textContent)).toEqual([
      '1 unread', '2 unread', '4 unread', '20 unread',
    ])
    await expect(canvas.queryByRole('button', { name: /on hold$/ })).toBeNull()
    await userEvent.click(await pick(/^Left a while 3$/))
    await expect(cards()).toHaveLength(3)
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Put 3 on hold' })).find((b) => b.checkVisibility())!)
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByText('Put on hold')).toBeVisible()
    await userEvent.click(await body.findByRole('button', { name: 'Undo' }))
  },
}

export const NextUpFiltersOnAPhone: Story = {
  args: { items: leftBehind },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Left a while/ }))
    const shown = (await canvas.findAllByRole('button', { name: 'Put 3 on hold' })).filter((b) => b.checkVisibility())
    await expect(shown).toHaveLength(1)
    await expect(shown[0]).toHaveClass('next-up-hold')
  },
}

export const NextUpFiltersBeside: Story = {
  args: { items: leftBehind, queue: 'beside' },
  play: async ({ canvas, userEvent }) => {
    const list = await canvas.findByRole('region', { name: 'Next up' })
    await userEvent.click(within(list).getByRole('button', { name: /^Left a while/ }))
    await expect(within(list).getAllByRole('link')).toHaveLength(3)
    await expect(within(list).getByRole('button', { name: 'Put 3 on hold' })).toBeVisible()
  },
}

export const AfterAMonthAway: Story = {
  args: {
    items: [{ ...notStarted[0], lastReadAt: daysAgo(62), previousChapterId: 7012, previousChapterLabel: 'Ch.12' }],
  },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Pick it up again')).toBeVisible()
    await expect(canvasElement.querySelector('.continue-hero-bar')).toBeNull()
    await expect(canvas.getByRole('link', { name: 'Reread Ch. 12' })).toHaveAttribute('href', '/read/7012')
  },
}

export const WithoutPageCount: Story = {
  args: { items: [continueReading[2], ...continueReading.slice(0, 2)] },
  play: async ({ canvasElement }) => {
    await expect(canvasElement.querySelector('.continue-hero-bar')).toBeNull()
  },
}

export const WithoutCover: Story = {
  args: { items: [{ ...notStarted[2], page: 4 }, ...continueReading.slice(0, 3)] },
}

export const ManyInNextUp: Story = {
  args: { items: [...continueReading, ...continueReading.map((i) => ({ ...i, chapterId: i.chapterId + 5000 }))] },
}

export const MenuInHero: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More options for Lanterns Over Kasumi' }))
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(() => expect(body.getByRole('menuitem', { name: 'Open series' })).toBeVisible())
  },
}

/** The hybrid: a Next up list in a card beside the hero, no tray, and the glance in the hero's right column or under the lead by width. */
export const QueueBeside: Story = {
  args: { queue: 'beside' },
  render: (args) => <ContinueHero {...args} glance={<ReadingWeeks days={heatmapDays} summary={progressSummary} hosted />} />,
  play: async ({ canvas, canvasElement }) => {
    const list = await canvas.findByRole('region', { name: 'Next up' })
    const glance = await canvas.findByRole('region', { name: 'Last 5 weeks' })
    await expect(canvasElement.querySelector('.continue-section')).toContainElement(glance)
    // Beside the hero, not inside it.
    await expect(canvasElement.querySelector('.continue-hero')).not.toContainElement(list)
    await expect(canvasElement.querySelector('.continue-lead')).toContainElement(list)
    await expect(canvasElement.querySelector('.continue-tray')).toBeNull()
    await expect(within(list).getByRole('link', { name: /Ashen Crown Regression/ })).toBeVisible()
  },
}

export const QueueBesideWithoutGlance: Story = {
  args: { queue: 'beside' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('region', { name: 'Next up' })).toBeVisible()
  },
}

// Series 1's lead: chapter 132 at page 12 of 24, eleven chapters left. Last pages cross into 131.
const lead = continueReading[0]
const lastPagesMsw = [
  http.get(api('/reader/series/:id/last-pages'), () =>
    HttpResponse.json({
      chapterId: lead.chapterId,
      chapterLabel: 'Ch.132',
      page: 11,
      pageCount: 24,
      finished: false,
      contentRating: 'safe',
      pages: [
        ...Array.from({ length: 12 }, (_, i) => ({ chapterId: lead.chapterId, chapterLabel: 'Ch.132', page: 11 - i, here: i === 0 })),
      ].slice(0, 9),
      offset: 0,
      strip: false,
    }),
  ),
  http.get(api('/reader/series/:id/reading-map'), () =>
    HttpResponse.json({
      chapters: Array.from({ length: 142 }, (_, i) => ({
        id: 1000 + i + 1,
        label: `Ch.${i + 1}`,
        number: i + 1,
        volume: null,
        read: i + 1 < 132,
        // Chapter 130 was read, then its file was removed.
        onDisk: i + 1 !== 130,
      })).map((c) => (c.id === 1132 ? { ...c, id: lead.chapterId } : c)),
    }),
  ),
]

export const LastPagesOpen: Story = {
  args: { items: continueReading.slice(0, 1) },
  parameters: { msw: lastPagesMsw },
  play: async ({ canvas, userEvent }) => {
    const pill = await canvas.findByRole('button', { name: 'Show last pages' })
    // The pill holds its place while the pages are asked for, and unlocks when they arrive.
    await waitFor(() => expect(pill).toBeEnabled())
    await userEvent.click(pill)
    await expect(await canvas.findByRole('link', { name: 'Open Ch. 132 at page 12' })).toHaveAttribute('href', '/read/1132?page=12')
    await expect(canvas.getByRole('button', { name: 'Hide last pages' })).toHaveAttribute('aria-expanded', 'true')
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Show last pages' })).toHaveAttribute('aria-expanded', 'false'))
  },
}

export const ReadingMapOpen: Story = {
  args: { items: continueReading.slice(0, 1) },
  parameters: { msw: lastPagesMsw },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /Show reading map, 11 chapters left/ }))
    const map = await canvas.findByRole('group', { name: 'Chapters you can read' })
    await expect(within(map).getByRole('button', { name: /Chapter 132, in progress, page 12 of 24/ })).toBeVisible()
    // The legend counts the same chapters the pill does: 1 in progress and 10 unread make 11 left.
    await expect(canvas.getByText('1 in progress')).toBeVisible()
    await expect(canvas.getByText('10 unread')).toBeVisible()
    await expect(canvas.getByText('Ch. 132 in progress')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Close' }))
  },
}

/** A read chapter whose file is gone keeps the read colour but sends you to its series, not the reader. */
export const ReadingMapChapterNotOnDisk: Story = {
  args: { items: continueReading.slice(0, 1) },
  parameters: { msw: lastPagesMsw },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /Show reading map/ }))
    const map = await canvas.findByRole('group', { name: 'Chapters you can read' })
    await userEvent.click(within(map).getByRole('button', { name: 'Chapter 130, read, not on disk' }))
    const popover = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Chapter 130, read, not on disk' })
    await expect(within(popover).getByText('Read, not on disk')).toBeVisible()
    await expect(within(popover).getByRole('button', { name: 'Open series' })).toBeVisible()
  },
}

/** A failed map load says so and offers Retry, instead of a skeleton that never resolves. */
export const ReadingMapFailed: Story = {
  args: { items: continueReading.slice(0, 1) },
  parameters: {
    msw: [
      lastPagesMsw[0],
      http.get(api('/reader/series/:id/reading-map'), () => failWith(500, 'The database is busy')),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /Show reading map/ }))
    await expect(await canvas.findByText("Couldn't load the reading map")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}
