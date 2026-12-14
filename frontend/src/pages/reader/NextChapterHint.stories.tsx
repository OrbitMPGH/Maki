import '../../styles/reader.css'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { renderToStaticMarkup } from 'react-dom/server'
import { expect } from 'storybook/test'
import { IconArrowDown, IconArrowUp, IconCheck, IconLoader2, type Icon } from '../../lib/icons'
import NextChapterHint from './NextChapterHint'

// Which icon the ring holds, told apart by its path.
const pathOf = (Glyph: Icon) => /\sd="([^"]+)"/.exec(renderToStaticMarkup(<Glyph size={16} />))?.[1]
const glyphOf = (root: HTMLElement) => root.querySelector('.reader-ring-glyph path')?.getAttribute('d')

const meta = {
  component: NextChapterHint,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: {
    progress: 0.55,
    pulling: false,
    atEnd: false,
    nextLabel: 'Chapter 135',
  },
  decorators: [
    (Story) => (
      <div className="reader-root">
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof NextChapterHint>

export default meta
type Story = StoryObj<typeof meta>

export const Scrolling: Story = {
  play: async ({ canvas, canvasElement }) => {
    await expect(canvas.getByText('Scroll')).toBeVisible()
    await expect(canvas.getByText('Chapter 135')).toBeVisible()
    await expect(glyphOf(canvasElement)).toBe(pathOf(IconArrowDown))
  },
}

export const Pulling: Story = {
  args: { pulling: true },
  play: async ({ canvas, canvasElement }) => {
    await expect(canvas.getByText('Pull up')).toBeVisible()
    await expect(glyphOf(canvasElement)).toBe(pathOf(IconArrowUp))
  },
}

export const ReadyToRelease: Story = {
  args: { pulling: true, progress: 1 },
  play: async ({ canvas, canvasElement }) => {
    await expect(canvas.getByText('Release')).toBeVisible()
    await expect(canvasElement.querySelector('[data-state="ready"]')).not.toBeNull()
    // The check means "let go now"; it belongs to this state alone.
    await expect(glyphOf(canvasElement)).toBe(pathOf(IconCheck))
  },
}

/** The meter filled and the next chapter is loading: full, solid, whatever the input does now. */
export const Opening: Story = {
  args: { opening: true, progress: 0.2 },
  play: async ({ canvas, canvasElement }) => {
    await expect(canvas.getByText('Opening')).toBeVisible()
    await expect(canvasElement.querySelector('[data-state="ready"]')).not.toBeNull()
    // A spinner while it opens; the check is for "release now".
    await expect(canvasElement.querySelector('.reader-ring-glyph[data-spin]')).not.toBeNull()
    await expect(glyphOf(canvasElement)).toBe(pathOf(IconLoader2))
  },
}

export const LastChapter: Story = {
  args: { atEnd: true, nextLabel: null, progress: 0 },
  play: async ({ canvas, canvasElement }) => {
    await expect(canvas.getByText('No more chapters')).toBeVisible()
    await expect(canvasElement.querySelector('.reader-ring-glyph[data-spin]')).toBeNull()
    // Nowhere to pull to, so no arrow pointing at one.
    await expect(glyphOf(canvasElement)).toBe(pathOf(IconCheck))
  },
}

/** With the bars up, the card sits above the bottom bar instead of under it. */
export const ClearsTheBottomBar: Story = {
  args: { pulling: true },
  decorators: [
    (Story) => (
      <>
        <Story />
        <div className="reader-bar reader-bar-bottom" data-visible="true" />
      </>
    ),
  ],
  play: async ({ canvasElement }) => {
    const card = canvasElement.querySelector<HTMLElement>('.reader-next-chapter-hint')!
    const bar = canvasElement.querySelector<HTMLElement>('.reader-bar-bottom')!
    await expect(card.getBoundingClientRect().bottom).toBeLessThanOrEqual(bar.getBoundingClientRect().top - 8)
  },
}

/** On a white ground: the card keeps its own dark surface, ring track included. */
export const OnALightGround: Story = {
  decorators: [
    (Story) => (
      <div className="reader-root" data-ground="light" style={{ background: '#ffffff' }}>
        <Story />
      </div>
    ),
  ],
  play: async ({ canvasElement }) => {
    // The track follows the reader's border token rather than a fixed white.
    const track = canvasElement.querySelector<SVGCircleElement>('.reader-ring-track')!
    const probe = document.createElement('span')
    probe.style.color = 'var(--reader-border-strong)'
    track.closest('.reader-card')!.append(probe)
    await expect(getComputedStyle(track).stroke).toBe(getComputedStyle(probe).color)
    probe.remove()
  },
}

export const NoNextLabel: Story = {
  args: { nextLabel: null, pulling: true },
  play: async ({ canvas }) => {
    await expect(canvas.getByText('Pull up for next chapter')).toBeVisible()
  },
}

export const LongLabel: Story = {
  args: { nextLabel: 'Chapter 22: What the lanterns remember when nobody is left to carry them' },
}
