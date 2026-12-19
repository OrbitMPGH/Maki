import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { getFail, getJson } from '../../../.storybook/mocks/api'
import { continueReading, notStarted, progressSummary } from '../../../.storybook/mocks/home'
import { heatmapDays } from '../../../.storybook/mocks/insights/stats'
import { bodyOf, clickBtn, dialogOf, isEnabled, noRole, noText, rolePlay, seeRole, seeText } from '../../../.storybook/storyHelpers'
import { ContinueHero } from './ContinueHero'
import { ReadingWeeks } from './ReadingWeeks'

const meta = {
  component: ContinueHero, tags: ['ai-generated'], args: { items: continueReading }, parameters: { layout: 'padded' },
} satisfies Meta<typeof ContinueHero>
export default meta
type Story = StoryObj<typeof meta>

const lead = continueReading[0]
const leadOnly = continueReading.slice(0, 1)
const lastPagesMsw = [
  getJson('/reader/series/:id/last-pages', {
    chapterId: lead.chapterId, chapterLabel: 'Ch.132', page: 11, pageCount: 24, finished: false, contentRating: 'safe', offset: 0, strip: false,
    pages: Array.from({ length: 9 }, (_, i) => ({ chapterId: lead.chapterId, chapterLabel: 'Ch.132', page: 11 - i, here: i === 0 })),
  }),
  getJson('/reader/series/:id/reading-map', {
    chapters: Array.from({ length: 142 }, (_, i) => ({
      id: i + 1 === 132 ? lead.chapterId : 1001 + i, label: `Ch.${i + 1}`, number: i + 1, volume: null, read: i + 1 < 132, onDisk: i + 1 !== 130,
    })),
  }),
]

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 2, name: 'Lanterns Over Kasumi' })).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('progressbar', { name: 'Reading progress' })).toHaveAttribute('aria-valuenow', '12'))
  },
}
export const NextUpStrip: Story = {
  play: async ({ canvas, canvasElement }) => {
    const heading = await canvas.findByRole('heading', { level: 2, name: 'Next up' })
    await expect(heading).toBeVisible()
    await expect(canvasElement.querySelector('.continue-lead > .continue-tray')).toContainElement(heading)
    await expect(canvas.queryByRole('link', { name: /Ashen Crown Regression/ })).not.toBeNull()
    await expect(canvas.getAllByRole('link', { name: /Lanterns Over Kasumi/ }).length).toBeGreaterThan(0)
  },
}
export const SingleSeries: Story = { args: { items: leadOnly }, play: async ({ canvas }) => { await noRole(canvas, 'heading', 'Next up') } }
export const NotStartedChapter: Story = {
  args: { items: notStarted },
  play: async ({ canvas }) => {
    await expect((await canvas.findAllByRole('link', { name: 'Start chapter' }))[0]).toBeVisible()
    await seeText(canvas, 'New chapter')
    await noText(canvas, 'Continue reading')
  },
}
export const WithoutPageCount: Story = {
  args: { items: [continueReading[2], ...continueReading.slice(0, 2)] },
  play: async ({ canvas }) => { await noRole(canvas, 'progressbar') },
}
export const WithoutCover: Story = { args: { items: [{ ...notStarted[2], page: 4 }, ...continueReading.slice(0, 3)] } }
export const ManyInNextUp: Story = { args: { items: [...continueReading, ...continueReading.map((i) => ({ ...i, chapterId: i.chapterId + 5000 }))] } }
export const MenuInHero: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'More options for Lanterns Over Kasumi')
    await seeRole(bodyOf(canvasElement), 'menuitem', 'Open series')
  },
}
export const QueueBeside: Story = {
  args: { queue: 'beside' },
  render: (args) => <ContinueHero {...args} glance={<ReadingWeeks days={heatmapDays} summary={progressSummary} hosted />} />,
  play: async ({ canvas, canvasElement }) => {
    const list = await canvas.findByRole('region', { name: 'Next up' })
    const glance = await canvas.findByRole('region', { name: 'Last 5 weeks' })
    await expect(canvasElement.querySelector('.continue-section')).toContainElement(glance)
    await expect(canvasElement.querySelector('.continue-hero')).not.toContainElement(list)
    await expect(canvasElement.querySelector('.continue-lead')).toContainElement(list)
    await expect(canvasElement.querySelector('.continue-tray')).toBeNull()
    await seeRole(within(list), 'link', /Ashen Crown Regression/)
  },
}
export const QueueBesideWithoutGlance: Story = { args: { queue: 'beside' }, play: rolePlay('region', 'Next up') }
export const LastPagesOpen: Story = {
  args: { items: leadOnly }, parameters: { msw: lastPagesMsw },
  play: async ({ canvas, userEvent }) => {
    await isEnabled(canvas, 'button', 'Show last pages')
    await clickBtn(canvas, userEvent, 'Show last pages')
    await expect(await canvas.findByRole('link', { name: 'Open Ch. 132 at page 12' })).toHaveAttribute('href', '/read/1132?page=12')
    await expect(canvas.getByRole('button', { name: 'Hide last pages' })).toHaveAttribute('aria-expanded', 'true')
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Show last pages' })).toHaveAttribute('aria-expanded', 'false'))
  },
}
export const ReadingMapOpen: Story = {
  args: { items: leadOnly }, parameters: { msw: lastPagesMsw },
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, /Show reading map, 11 chapters left/)
    await seeRole(within(await canvas.findByRole('group', { name: 'Chapters you can read' })), 'button', /Chapter 132, in progress, page 12 of 24/)
    await seeText(canvas, '1 in progress', '10 unread', 'Ch. 132 in progress')
    await clickBtn(canvas, userEvent, 'Close')
  },
}
export const ReadingMapChapterNotOnDisk: Story = {
  args: { items: leadOnly }, parameters: { msw: lastPagesMsw },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, /Show reading map/)
    await clickBtn(within(await canvas.findByRole('group', { name: 'Chapters you can read' })), userEvent, 'Chapter 130, read, not on disk')
    const pop = await dialogOf('Chapter 130, read, not on disk', canvasElement)
    await seeText(pop, 'Read, not on disk')
    await seeRole(pop, 'button', 'Open series')
  },
}
export const ReadingMapFailed: Story = {
  args: { items: leadOnly }, parameters: { msw: [lastPagesMsw[0], getFail('/reader/series/:id/reading-map', 500, 'The database is busy')] },
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, /Show reading map/)
    await seeText(canvas, "Couldn't load the reading map")
    await seeRole(canvas, 'button', 'Retry')
  },
}
