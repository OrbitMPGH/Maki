import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { activityFor } from '../../../.storybook/mocks/insights'
import { RewindIntro } from './RewindIntro'

const meta = {
  component: RewindIntro,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: {
    stats: activityFor('2026-01-01', '2026-12-31', 'rich'),
    label: '2026',
    onClose: fn(),
  },
} satisfies Meta<typeof RewindIntro>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvasElement }) => {
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('dialog', { name: '2026 Rewind' })).toBeVisible()
    await expect(await body.findByText('Your 2026')).toBeVisible()
  },
}

export const Pausing: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await body.findByRole('button', { name: 'Close Rewind' })
    // Under reduced motion (as the test runner emulates) slides never advance on their own, so
    // there is nothing to pause.
    if (window.matchMedia('(prefers-reduced-motion: reduce)').matches) {
      await expect(body.queryByRole('button', { name: /Pause Rewind|Resume Rewind/ })).toBeNull()
      return
    }
    const pause = await body.findByRole('button', { name: 'Pause Rewind' })
    await userEvent.click(pause)
    await waitFor(() => expect(body.getByRole('button', { name: 'Resume Rewind' })).toHaveAttribute('aria-pressed', 'true'))
  },
}

export const ArrowKeysMoveBetweenSlides: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await body.findByText('Your 2026')
    await userEvent.keyboard('{ArrowRight}')
    await waitFor(() => expect(body.getByText('chapters read')).toBeVisible(), { timeout: 4000 })
    await userEvent.keyboard('{ArrowLeft}')
    await waitFor(() => expect(body.getByText('Your 2026')).toBeVisible(), { timeout: 4000 })
  },
}

/** Previous and next are visible buttons; the one at an end stays focusable, and each slide is announced. */
export const SlideButtons: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await body.findByText('Your 2026')
    const previous = body.getByRole('button', { name: 'Previous slide' })
    await expect(previous).toHaveAttribute('aria-disabled', 'true')
    await waitFor(() => expect(body.getByText(/^Slide 1 of \d+\. .*Your 2026/)).toBeInTheDocument())
    await userEvent.click(body.getByRole('button', { name: 'Next slide' }))
    await waitFor(() => expect(body.getByText('chapters read')).toBeVisible(), { timeout: 4000 })
    await waitFor(() => expect(body.getByText(/^Slide 2 of \d+\./)).toBeInTheDocument())
    previous.focus()
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(body.getByText('Your 2026')).toBeVisible(), { timeout: 4000 })
    await expect(previous).toHaveFocus()
  },
}

export const EscapeCloses: Story = {
  play: async ({ canvasElement, userEvent, args }) => {
    const body = within(canvasElement.ownerDocument.body)
    await body.findByRole('dialog')
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
  },
}

export const CloseButton: Story = {
  play: async ({ canvasElement, userEvent, args }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('button', { name: 'Close Rewind' }))
    await expect(args.onClose).toHaveBeenCalledOnce()
  },
}

/** A year with nothing to count is only the title: there is no empty summary slide after it. */
export const QuietYear: Story = {
  args: { stats: activityFor('2026-01-01', '2026-12-31', 'untracked') },
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await body.findByText('Your 2026')
    await userEvent.keyboard('{ArrowRight}')
    await expect(body.getByText('Your 2026')).toBeVisible()
    await expect(canvasElement.ownerDocument.body.querySelector('.rewind-summary-grid')).toBeNull()
    // The last slide has nothing left to pause.
    await expect(body.queryByRole('button', { name: 'Pause Rewind' })).toBeNull()
  },
}
