import { expect, isDisabled, isEnabled, noRole, qCount, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { IconBook } from '@/lib/icons'
import { Rail } from './Rail'
import { SectionHeader } from './SectionHeader'

const swatches = (count: number) =>
  Array.from({ length: count }, (_, i) => (
    <div key={i} className="discover-rail-item">
      <div style={{ aspectRatio: '2 / 3', borderRadius: 12, display: 'grid', placeItems: 'center', color: '#fff', fontWeight: 700, background: `hsl(${(i * 37) % 360}, 45%, 38%)` }}>{i + 1}</div>
    </div>
  ))
const meta = {
  component: Rail, tags: ['ai-generated'], parameters: { layout: 'padded' }, args: { children: swatches(24) },
  decorators: [(Story) => <div><SectionHeader icon={IconBook} title="Continue reading" /><Story /></div>],
} satisfies Meta<typeof Rail>

export default meta
type Story = StoryObj<typeof meta>
export const Overflowing: Story = {
  play: async ({ canvas, userEvent }) => {
    const forward = await canvas.findByRole('button', { name: 'Scroll forward' })
    await wf(() => expect(forward).toBeEnabled())
    await isDisabled(canvas, 'button', 'Scroll back')
    await userEvent.click(forward)
    await isEnabled(canvas, 'button', 'Scroll back')
  },
}
export const FitsWithoutScrolling: Story = {
  args: { children: swatches(3) },
  play: async ({ canvas, canvasElement }) => { await qCount(canvasElement, '.discover-rail-item', 3); await noRole(canvas, 'button', 'Scroll forward') },
}
export const KeepsFadeAfterScrollingAway: Story = {
  decorators: [(Story) => <><Story /><div style={{ height: '400vh' }} /></>],
  play: async ({ canvasElement }) => {
    const rail = canvasElement.querySelector<HTMLElement>('.discover-rail')!
    await wf(() => expect(rail).toHaveAttribute('data-fade-end'))
    const page = document.scrollingElement!
    for (const top of [page.scrollHeight, 0, page.scrollHeight, 0]) { page.scrollTop = top; await new Promise((r) => setTimeout(r, 250)) }
    await wf(() => expect(rail).toHaveAttribute('data-fade-end'))
    await expect(rail.scrollWidth).toBeGreaterThan(rail.clientWidth)
  },
}
export const Engine: Story = {
  args: { engine: true }, play: async ({ canvasElement }) => { await wf(() => expect(canvasElement.querySelector('.discover-rail')).toHaveAttribute('data-engine', 'true')) },
}
