import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { continueReading, notStarted } from '../../../.storybook/mocks/home'
import { ReadingRail } from './ReadingRail'

const meta = {
  component: ReadingRail,
  tags: ['ai-generated'],
  args: { items: continueReading },
  parameters: { layout: 'padded' },
} satisfies Meta<typeof ReadingRail>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('link', { name: /Lanterns Over Kasumi/ })).toHaveAttribute('href', '/read/1132'))
    await waitFor(() => expect(canvas.getAllByRole('button', { name: /more options for/i })).toHaveLength(continueReading.length))
  },
}

export const NotStartedAndNoCover: Story = {
  args: { items: notStarted },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByText('Start')).toHaveLength(notStarted.length))
  },
}

export const SingleItem: Story = {
  args: { items: continueReading.slice(0, 1) },
}

/**
 * A Kavita import has no page count, so no fraction to draw; its card keeps the bar's space so the
 * pills along the rail stay level.
 */
export const ResumeBarSpacer: Story = {
  args: { items: continueReading.slice(1, 4) },
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelectorAll('.home-resume-bar')).toHaveLength(3))
    const spacer = canvasElement.querySelector<HTMLElement>('.home-resume-bar[data-empty]')!
    await expect(getComputedStyle(spacer).visibility).toBe('hidden')
    const rows = [...canvasElement.querySelectorAll<HTMLElement>('.cover-row')].map((r) => r.getBoundingClientRect().top)
    await expect(new Set(rows).size).toBe(1)
  },
}
