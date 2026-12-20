import { expect, noText, qCount, seeText, wf, type Meta, type Scope, type StoryObj } from '@sb/storyHelpers'
import { FigureStrip } from './FigureStrip'

const itemOf = (c: Scope, label: string) => c.getByText(label).closest('.figure-strip-item')
const meta = {
  component: FigureStrip, tags: ['ai-generated'],
  args: { figures: [{ label: 'Queued', value: 12 }, { label: 'Downloading', value: 3, tone: 'info' }, { label: 'Completed', value: 1480, tone: 'ok' }, { label: 'Failed', value: 0, tone: 'danger' }] },
} satisfies Meta<typeof FigureStrip>

export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, '1,480')
    await wf(() => expect(itemOf(canvas, 'Failed')).toHaveAttribute('data-zero', 'true'))
    await wf(() => expect(itemOf(canvas, 'Downloading')).not.toHaveAttribute('data-zero'))
  },
}
export const Flush: Story = { args: { flush: true } }
export const WithDelta: Story = {
  args: { deltaLabel: 'vs previous 30 days', figures: [{ label: 'Chapters', value: 1284, delta: 0.12 }, { label: 'Pages', value: 0, delta: -1 }, { label: 'Time read', value: '14h 20m', delta: -0.08 }] },
  play: async ({ canvas, canvasElement }) => {
    await wf(() => expect(canvas.getByText('+12%')).toHaveAttribute('title', 'vs previous 30 days'))
    await qCount(canvasElement, '.figure-strip-delta', 2)
  },
}
export const FormattedWithHints: Story = {
  args: { figures: [{ label: 'You finish', value: '62%', hint: '31 of 50 series' }, { label: 'Typical chapter', value: '-', zero: true }, { label: 'Biggest day', value: '24 chapters' }] },
  play: async ({ canvas }) => { await seeText(canvas, '31 of 50 series'); await wf(() => expect(itemOf(canvas, 'Typical chapter')).toHaveAttribute('data-zero', 'true')) },
}
export const Loading: Story = { args: { loading: true }, play: async ({ canvas }) => { await seeText(canvas, 'Completed'); await noText(canvas, '1,480') } }
