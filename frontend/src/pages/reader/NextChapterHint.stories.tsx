import '../../styles/reader.css'
import type { ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { renderToStaticMarkup } from 'react-dom/server'
import { expect } from 'storybook/test'
import { IconArrowDown, IconArrowUp, IconCheck, IconLoader2, type Icon } from '../../lib/icons'
import NextChapterHint from './NextChapterHint'

const pathOf = (Glyph: Icon) => /\sd="([^"]+)"/.exec(renderToStaticMarkup(<Glyph size={16} />))?.[1]
const glyphOf = (root: HTMLElement) => root.querySelector('.reader-ring-glyph path')?.getAttribute('d')

const meta = {
  component: NextChapterHint,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: { progress: 0.55, pulling: false, atEnd: false, nextLabel: 'Chapter 135' },
  decorators: [(Story) => <div className="reader-root"><Story /></div>],
} satisfies Meta<typeof NextChapterHint>

export default meta
type Story = StoryObj<typeof meta>

const hint = (
  args: Partial<ComponentProps<typeof NextChapterHint>>,
  texts: string[],
  glyph: Icon,
  opts?: { ready?: boolean; spin?: boolean },
): Story => ({
  args,
  play: async ({ canvas: c, canvasElement: el }) => {
    for (const t of texts) await expect(c.getByText(t)).toBeVisible()
    if (opts?.ready) await expect(el.querySelector('[data-state="ready"]')).not.toBeNull()
    if (opts?.spin === true) await expect(el.querySelector('.reader-ring-glyph[data-spin]')).not.toBeNull()
    if (opts?.spin === false) await expect(el.querySelector('.reader-ring-glyph[data-spin]')).toBeNull()
    await expect(glyphOf(el)).toBe(pathOf(glyph))
  },
})

export const Scrolling: Story = hint({}, ['Scroll', 'Chapter 135'], IconArrowDown)
export const Pulling: Story = hint({ pulling: true }, ['Pull up'], IconArrowUp)
export const ReadyToRelease: Story = hint({ pulling: true, progress: 1 }, ['Release'], IconCheck, { ready: true })
export const Opening: Story = hint({ opening: true, progress: 0.2 }, ['Opening'], IconLoader2, { ready: true, spin: true })
export const LastChapter: Story = hint({ atEnd: true, nextLabel: null, progress: 0 }, ['No more chapters'], IconCheck, { spin: false })

export const ClearsTheBottomBar: Story = {
  args: { pulling: true },
  decorators: [(Story) => (<><Story /><div className="reader-bar reader-bar-bottom" data-visible="true" /></>)],
  play: async ({ canvasElement: el }) => {
    const card = el.querySelector<HTMLElement>('.reader-next-chapter-hint')!
    const bar = el.querySelector<HTMLElement>('.reader-bar-bottom')!
    await expect(card.getBoundingClientRect().bottom).toBeLessThanOrEqual(bar.getBoundingClientRect().top - 8)
  },
}

export const OnALightGround: Story = {
  decorators: [(Story) => <div className="reader-root" data-ground="light" style={{ background: '#ffffff' }}><Story /></div>],
  play: async ({ canvasElement: el }) => {
    const track = el.querySelector<SVGCircleElement>('.reader-ring-track')!
    const probe = document.createElement('span')
    probe.style.color = 'var(--reader-border-strong)'
    track.closest('.reader-card')!.append(probe)
    await expect(getComputedStyle(track).stroke).toBe(getComputedStyle(probe).color)
    probe.remove()
  },
}

export const NoNextLabel: Story = {
  args: { nextLabel: null, pulling: true },
  play: async ({ canvas: c }) => { await expect(c.getByText('Pull up for next chapter')).toBeVisible() },
}

export const LongLabel: Story = { args: { nextLabel: 'Chapter 22: What the lanterns remember when nobody is left to carry them' } }
