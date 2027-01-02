import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { IconBook } from '../../lib/icons'
import { Rail } from './Rail'
import { RailEndCard } from './RailEndCard'
import { SectionHeader } from './SectionHeader'

const onAll = fn()

function swatches(count: number) {
  return Array.from({ length: count }, (_, i) => (
    <div key={i} className="discover-rail-item">
      <div
        style={{
          aspectRatio: '2 / 3',
          borderRadius: 12,
          display: 'grid',
          placeItems: 'center',
          color: '#fff',
          fontWeight: 700,
          background: `hsl(${(i * 37) % 360}, 45%, 38%)`,
        }}
      >
        {i + 1}
      </div>
    </div>
  ))
}

const meta = {
  component: Rail,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  args: { children: swatches(24) },
  decorators: [
    (Story) => (
      <div>
        <SectionHeader icon={IconBook} title="Continue reading" />
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof Rail>

export default meta
type Story = StoryObj<typeof meta>

export const Overflowing: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const forward = await canvas.findByRole('button', { name: 'Scroll forward' })
    await expect(canvas.queryByRole('button', { name: 'Scroll back' })).toBeNull()
    // The middle of the first card, not of the scroller with its scrollbar.
    const card = canvasElement.querySelector('.discover-rail-item')!.getBoundingClientRect()
    const button = forward.getBoundingClientRect()
    await expect(Math.abs((button.top + button.bottom - card.top - card.bottom) / 2)).toBeLessThanOrEqual(1)
    await userEvent.click(forward)
    await expect(await canvas.findByRole('button', { name: 'Scroll back' })).toBeInTheDocument()
  },
}

/** Quick presses add up, and the button at the end hands its focus to the other. */
export const QuickPresses: Story = {
  play: async ({ canvas, canvasElement }) => {
    const rail = canvasElement.querySelector<HTMLElement>('.discover-rail')!
    const forward = await canvas.findByRole('button', { name: 'Scroll forward' })
    forward.focus()
    for (let i = 0; i < 5; i++) forward.click()
    await waitFor(() => expect(rail.scrollLeft).toBeGreaterThanOrEqual(rail.scrollWidth - rail.clientWidth - 1), { timeout: 4000 })
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Scroll back' })).toHaveFocus())
    await expect(canvas.queryByRole('button', { name: 'Scroll forward' })).toBeNull()
  },
}

export const RightToLeft: Story = {
  beforeEach: () => () => {
    document.documentElement.dir = 'ltr'
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    document.documentElement.dir = 'rtl'
    const rail = canvasElement.querySelector<HTMLElement>('.discover-rail')!
    const forward = await canvas.findByRole('button', { name: 'Scroll forward' })
    await expect(forward.getBoundingClientRect().left).toBeLessThan(rail.getBoundingClientRect().left + 40)
    await userEvent.click(forward)
    await waitFor(() => expect(rail.scrollLeft).toBeLessThan(-100))
    await expect(await canvas.findByRole('button', { name: 'Scroll back' })).toBeInTheDocument()
  },
}

export const FitsWithoutScrolling: Story = {
  args: { children: swatches(3) },
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelectorAll('.discover-rail-item')).toHaveLength(3))
    await expect(canvas.queryByRole('button', { name: 'Scroll forward' })).toBeNull()
  },
}

/** Offscreen, the cards are skipped (content-visibility: auto); back on screen the end must still fade. */
export const KeepsFadeAfterScrollingAway: Story = {
  decorators: [
    (Story) => (
      <>
        <Story />
        <div style={{ height: '400vh' }} />
      </>
    ),
  ],
  play: async ({ canvasElement }) => {
    const rail = canvasElement.querySelector<HTMLElement>('.discover-rail')!
    await waitFor(() => expect(rail).toHaveAttribute('data-fade-end'))
    const page = document.scrollingElement!
    for (const top of [page.scrollHeight, 0, page.scrollHeight, 0]) {
      page.scrollTop = top
      await new Promise((resolve) => setTimeout(resolve, 250))
    }
    await waitFor(() => {
      expect(rail).toHaveAttribute('data-fade-end')
      expect(rail.scrollWidth).toBeGreaterThan(rail.clientWidth)
    })
  },
}

export const Engine: Story = {
  args: { engine: true },
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('.discover-rail')).toHaveAttribute('data-engine', 'true'))
  },
}

const covers = Array.from({ length: 3 }, () => ({ coverUrl: null }))

export const EndCard: Story = {
  args: { end: <RailEndCard of="Continue reading" items={covers} count={52} order="Newest first" onClick={onAll} /> },
  play: async ({ canvas, userEvent }) => {
    onAll.mockClear()
    await userEvent.click(await canvas.findByRole('button', { name: /^All 52/ }))
    await expect(onAll).toHaveBeenCalledOnce()
  },
}

/** Without a number that is true the card says what the heading says. */
export const EndCardWithoutNumber: Story = {
  args: { children: swatches(3), end: <RailEndCard of="Continue reading" items={covers} to="/library" /> },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: /^Show all/ })).toHaveAttribute('href', '/library')
  },
}

/** Too few titles for a card that offers more of them. */
export const NoEndCardOnAShortRail: Story = {
  args: { children: swatches(2), end: <RailEndCard of="Continue reading" items={covers.slice(1)} to="/library" /> },
  play: async ({ canvas, canvasElement }) => {
    await expect(canvas.queryByRole('link')).toBeNull()
    await expect(canvasElement.querySelector('.rail-end-item')).not.toBeVisible()
  },
}
