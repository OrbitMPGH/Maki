import { expect, qCount, roleAttr, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { continueReading, notStarted } from '@sb/mocks/home'
import { ReadingRail } from './ReadingRail'

const meta = { component: ReadingRail, tags: ['ai-generated'], args: { items: continueReading }, parameters: { layout: 'padded' } } satisfies Meta<typeof ReadingRail>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = {
  play: async ({ canvas }) => {
    await roleAttr(canvas, 'link', /Lanterns Over Kasumi/, 'href', '/read/1132')
    await wf(() => expect(canvas.getAllByRole('button', { name: /more options for/i })).toHaveLength(continueReading.length))
  },
}
export const NotStartedAndNoCover: Story = { args: { items: notStarted }, play: async ({ canvas }) => { await wf(() => expect(canvas.getAllByText('Start')).toHaveLength(notStarted.length)) } }
export const SingleItem: Story = { args: { items: continueReading.slice(0, 1) } }
export const ResumeBarSpacer: Story = {
  args: { items: continueReading.slice(1, 4) },
  play: async ({ canvasElement }) => {
    await qCount(canvasElement, '.home-resume-bar', 3)
    await expect(getComputedStyle(canvasElement.querySelector<HTMLElement>('.home-resume-bar[data-empty]')!).visibility).toBe('hidden')
    await expect(new Set([...canvasElement.querySelectorAll<HTMLElement>('.cover-row')].map((r) => r.getBoundingClientRect().top)).size).toBe(1)
  },
}
