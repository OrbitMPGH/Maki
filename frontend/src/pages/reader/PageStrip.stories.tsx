import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { pageUrlsFor } from '../../../.storybook/mocks/entry/fixtures'
import { calledWith, clickBtn, seeRoles } from '../../../.storybook/storyHelpers'
import PageStrip from './PageStrip'

const meta = {
  component: PageStrip,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: { urls: pageUrlsFor(1132, 18, true), page: 5, bookmarks: new Set([3, 9]), notedPages: new Set([1, 9]), onSelect: fn(), rtl: true },
  decorators: [(Story) => <div className="reader-root"><div className="reader-strip-wrap" data-visible="true"><Story /></div></div>],
} satisfies Meta<typeof PageStrip>

export default meta
type Story = StoryObj<typeof meta>

export const RightToLeft: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Go to page 6' })).toHaveAttribute('aria-current', 'true'))
    await seeRoles(canvas, 'button', 'Go to page 4 (bookmarked)', 'Go to page 10 (bookmarked, has notes)')
    await expect(await canvas.findByRole('button', { name: 'Go to page 2 (has notes)' })).toHaveAttribute('data-noted', 'true')
    await clickBtn(canvas, userEvent, 'Go to page 8')
    await calledWith(args.onSelect, 7)
  },
}

export const LeftToRight: Story = { args: { rtl: false, page: 0 } }
export const LongChapter: Story = { args: { urls: pageUrlsFor(3040, 60, true), page: 41, bookmarks: new Set<number>() } }

export const ThumbnailsThatFail: Story = {
  args: { urls: Array.from({ length: 8 }, (_, i) => `data:image/png;base64,AAAA#${i}`), page: 2, bookmarks: new Set<number>() },
  play: async ({ canvasElement }) => {
    const images = [...canvasElement.querySelectorAll<HTMLImageElement>('.reader-strip-item img')]
    await expect(images).toHaveLength(8)
    await waitFor(() => expect(images.every((img) => img.complete && img.naturalWidth === 0)).toBe(true))
    for (const img of images) await expect(img.getBoundingClientRect().width).toBeCloseTo(64, 0)
  },
}
