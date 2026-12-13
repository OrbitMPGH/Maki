import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { activityFor } from '../../../.storybook/mocks/insights'
import { RewindIntro } from './RewindIntro'

// slides.tsx only exports `buildSlides`, so the stories play the real overlay and step through it.
const stats = activityFor('2026-01-01', '2026-12-31', 'rich')

const meta = {
  component: RewindIntro,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: { stats, label: '2026', onClose: fn() },
} satisfies Meta<typeof RewindIntro>

export default meta
type Story = StoryObj<typeof meta>

const SLIDES: (string | RegExp)[] = [
  'Your 2026',
  'chapters read',
  'spent in the reader',
  'was your busiest month',
  'was your most read series',
  'was what you kept coming back to',
  'series added',
  /series finished/,
  /series dropped/,
  'in the reader',
]

/** Steps through every slide in order with the arrow key. */
export const AllSlides: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await body.findByRole('dialog')
    for (const [i, text] of SLIDES.entries()) {
      if (i > 0) await userEvent.keyboard('{ArrowRight}')
      // The live region repeats the slide's text for screen readers, so it is left out of the match.
      await waitFor(() => expect(body.getByText(text, { ignore: 'script, style, [aria-live]' })).toBeVisible())
    }
  },
}

/** One finished series gets its own poster and title instead of a fan of covers. */
export const SingleFinish: Story = {
  args: { stats: { ...stats, finished: stats.finished.slice(0, 1) } },
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await body.findByRole('dialog')
    for (let i = 0; i < 7; i++) await userEvent.keyboard('{ArrowRight}')
    await waitFor(() => expect(body.getByText('The Ninth Kitchen')).toBeVisible())
  },
}

/** One dropped series has one cover to show, so it stands alone, muted, instead of an empty fan. */
export const SingleDrop: Story = {
  args: { stats: { ...stats, dropped: stats.dropped.slice(0, 1) } },
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await body.findByRole('dialog')
    for (let i = 0; i < 8; i++) await userEvent.keyboard('{ArrowRight}')
    await waitFor(() => expect(body.getByText('1 series dropped', { ignore: 'script, style, [aria-live]' })).toBeVisible())
    await waitFor(() =>
      expect(canvasElement.ownerDocument.querySelector('.rewind-poster[data-muted]')).not.toBeNull(),
    )
  },
}
