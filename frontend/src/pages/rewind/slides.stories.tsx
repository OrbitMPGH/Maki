import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { activityFor } from '../../../.storybook/mocks/insights'
import { bodyOf } from '../../../.storybook/storyHelpers'
import { RewindIntro } from './RewindIntro'

const stats = activityFor('2026-01-01', '2026-12-31', 'rich')
const SLIDES: (string | RegExp)[] = [
  'Your 2026', 'chapters read', 'spent in the reader', 'was your busiest month', 'was your most read series',
  'was what you kept coming back to', 'series added', /series finished/, /series dropped/, 'in the reader',
]
async function stepTo(el: HTMLElement, user: { keyboard: (k: string) => Promise<void> }, steps: number) {
  const b = bodyOf(el)
  await b.findByRole('dialog')
  for (let i = 0; i < steps; i++) await user.keyboard('{ArrowRight}')
  return b
}

const meta = {
  component: RewindIntro, tags: ['ai-generated'], parameters: { layout: 'fullscreen' },
  args: { stats, label: '2026', onClose: fn() },
} satisfies Meta<typeof RewindIntro>
export default meta
type Story = StoryObj<typeof meta>

export const AllSlides: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const b = await stepTo(canvasElement, userEvent, 0)
    for (const [i, text] of SLIDES.entries()) {
      if (i > 0) await userEvent.keyboard('{ArrowRight}')
      await waitFor(() => expect(b.getByText(text, { ignore: 'script, style, [aria-live]' })).toBeVisible())
    }
  },
}
export const SingleFinish: Story = {
  args: { stats: { ...stats, finished: stats.finished.slice(0, 1) } },
  play: async ({ canvasElement, userEvent }) => {
    const b = await stepTo(canvasElement, userEvent, 7)
    await waitFor(() => expect(b.getByText('The Ninth Kitchen')).toBeVisible())
  },
}
export const SingleDrop: Story = {
  args: { stats: { ...stats, dropped: stats.dropped.slice(0, 1) } },
  play: async ({ canvasElement, userEvent }) => {
    const b = await stepTo(canvasElement, userEvent, 8)
    await waitFor(() => expect(b.getByText('1 series dropped', { ignore: 'script, style, [aria-live]' })).toBeVisible())
    await waitFor(() => expect(canvasElement.ownerDocument.querySelector('.rewind-poster[data-muted]')).not.toBeNull())
  },
}
