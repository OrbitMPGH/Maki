import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import PageScrubber from './PageScrubber'

const meta = {
  component: PageScrubber,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  args: {
    count: 18,
    page: 5,
    shownTo: 5,
    rtl: false,
    onSeek: fn(),
    thumbs: [],
  },
  decorators: [
    (Story) => (
      <div className="reader-root" style={{ position: 'relative', height: 80, padding: '24px 16px' }}>
        <div style={{ display: 'flex' }}>
          <Story />
        </div>
      </div>
    ),
  ],
} satisfies Meta<typeof PageScrubber>

export default meta
type Story = StoryObj<typeof meta>

export const BookmarksAndNotes: Story = {
  args: { bookmarked: new Set([3, 9]), noted: new Set([9, 12]) },
  play: async ({ canvas }) => {
    await canvas.findByRole('slider', { name: 'Page' })
  },
}

export const HoverPreviewGlides: Story = {
  play: async ({ canvas, canvasElement }) => {
    const slider = await canvas.findByRole('slider', { name: 'Page' })
    const track = canvasElement.querySelector<HTMLElement>('.reader-scrub-track')!
    const box = track.getBoundingClientRect()
    slider.dispatchEvent(
      new PointerEvent('pointermove', {
        bubbles: true,
        pointerType: 'mouse',
        clientX: box.left + box.width * 0.4,
        clientY: box.top + box.height / 2,
      }),
    )
    const preview = await canvas.findByText(/\/ 18/)
    await expect(preview).toBeVisible()
    const pos = canvasElement.querySelector<HTMLElement>('.reader-scrub-preview-pos')!
    const firstX = pos.style.getPropertyValue('--reader-scrub-x')
    slider.dispatchEvent(
      new PointerEvent('pointermove', {
        bubbles: true,
        pointerType: 'mouse',
        clientX: box.left + box.width * 0.7,
        clientY: box.top + box.height / 2,
      }),
    )
    await waitFor(() => expect(pos.style.getPropertyValue('--reader-scrub-x')).not.toBe(firstX))
  },
}
