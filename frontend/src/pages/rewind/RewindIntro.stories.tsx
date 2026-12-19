import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { activityFor } from '../../../.storybook/mocks/insights'
import { bodyOf, clickBtn, noRole, seeRole, seeText, type ClickUser } from '../../../.storybook/storyHelpers'
import { formatNumber } from '../../format'
import { RewindIntro } from './RewindIntro'

const richStats = activityFor('2026-01-01', '2026-12-31', 'rich')
const escape = (t: string) => t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
const chaptersSpoken = () => new RegExp(`^Slide 2 of \\d+\\. ${escape(formatNumber(richStats.totals.chaptersRead))} chapters read\\.`)

function withMotion() {
  const realMatchMedia = window.matchMedia.bind(window)
  window.matchMedia = (q: string) => {
    const list = realMatchMedia(q)
    return q === '(prefers-reduced-motion: reduce)'
      ? ({ ...list, matches: false, addEventListener: () => {}, removeEventListener: () => {} } as MediaQueryList)
      : list
  }
  return () => { window.matchMedia = realMatchMedia }
}
async function navClearOfText(el: HTMLElement, user: ClickUser) {
  const doc = el.ownerDocument
  const body = bodyOf(el)
  await body.findByText('Your 2026')
  const overlaps = (a: DOMRect, b: DOMRect) => a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom
  const next = body.getByRole('button', { name: 'Next slide' })
  for (;;) {
    const navs = [...doc.querySelectorAll('.rewind-nav')].map((n) => n.getBoundingClientRect())
    const walker = doc.createTreeWalker(doc.querySelector('.rewind-slide')!, NodeFilter.SHOW_TEXT)
    const boxes: [string, DOMRect][] = []
    for (let n = walker.nextNode(); n; n = walker.nextNode()) {
      if (!n.textContent?.trim()) continue
      const range = doc.createRange()
      range.selectNodeContents(n)
      boxes.push([n.textContent, range.getBoundingClientRect()])
    }
    for (const b of doc.querySelectorAll('.rewind-controls button')) boxes.push([b.getAttribute('aria-label') ?? '', b.getBoundingClientRect()])
    for (const [label, box] of boxes) {
      if (box.width === 0) continue
      for (const nav of navs) await expect(overlaps(nav, box), label).toBe(false)
    }
    if (next.getAttribute('aria-disabled') === 'true') break
    await user.click(next)
  }
}

const meta = {
  component: RewindIntro, tags: ['ai-generated'], parameters: { layout: 'fullscreen' },
  args: { stats: richStats, label: '2026', onClose: fn() },
} satisfies Meta<typeof RewindIntro>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvasElement }) => { const b = bodyOf(canvasElement); await seeRole(b, 'dialog', '2026 Rewind'); await seeText(b, 'Your 2026') },
}
export const Pausing: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await b.findByRole('button', { name: 'Close Rewind' })
    if (window.matchMedia('(prefers-reduced-motion: reduce)').matches) { await noRole(b, 'button', /Pause Rewind|Resume Rewind/); return }
    await clickBtn(b, userEvent, 'Pause Rewind')
    await waitFor(() => expect(b.getByRole('button', { name: 'Resume Rewind' })).toHaveAttribute('aria-pressed', 'true'))
  },
}
export const ArrowKeysMoveBetweenSlides: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await b.findByText('Your 2026')
    await userEvent.keyboard('{ArrowRight}')
    await waitFor(() => expect(b.getByText('chapters read')).toBeVisible(), { timeout: 4000 })
    await userEvent.keyboard('{ArrowLeft}')
    await waitFor(() => expect(b.getByText('Your 2026')).toBeVisible(), { timeout: 4000 })
  },
}
export const SlideButtons: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await b.findByText('Your 2026')
    const previous = b.getByRole('button', { name: 'Previous slide' })
    await expect(previous).toHaveAttribute('aria-disabled', 'true')
    await waitFor(() => expect(b.getByText(/^Slide 1 of \d+\. .*Your 2026/)).toBeInTheDocument())
    await userEvent.click(b.getByRole('button', { name: 'Next slide' }))
    await waitFor(() => expect(b.getByText('chapters read')).toBeVisible(), { timeout: 4000 })
    await waitFor(() => expect(b.getByText(chaptersSpoken())).toBeInTheDocument())
    previous.focus()
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(b.getByText('Your 2026')).toBeVisible(), { timeout: 4000 })
    await expect(previous).toHaveFocus()
  },
}
export const SlideAnnouncementWithMotion: Story = {
  beforeEach: withMotion, parameters: { realMotion: true },
  play: async ({ canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await b.findByText('Your 2026')
    await clickBtn(b, userEvent, 'Pause Rewind')
    await userEvent.keyboard('{ArrowRight}')
    await waitFor(() => expect(b.getByText(chaptersSpoken())).toBeInTheDocument())
    const next = b.getByRole('button', { name: 'Next slide' })
    while (next.getAttribute('aria-disabled') !== 'true') {
      b.getByRole('button', { name: /Pause Rewind|Resume Rewind/ }).focus()
      await userEvent.keyboard('{ArrowRight}')
    }
    await waitFor(() => expect(b.getByRole('button', { name: 'Close Rewind' })).toHaveFocus())
  },
}
export const NavClearOfTextOnPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile2' } }, globals: { viewport: { value: 'mobile2', isRotated: false } },
  play: async ({ canvasElement, userEvent }) => navClearOfText(canvasElement, userEvent),
}
export const NavClearOfTextAtNarrowDesktop: Story = {
  parameters: { viewport: { options: { narrow640: { name: 'Narrow 640', styles: { width: '640px', height: '720px' }, type: 'tablet' } } } },
  globals: { viewport: { value: 'narrow640', isRotated: false } },
  play: async ({ canvasElement, userEvent }) => { await expect(window.innerWidth).toBe(640); await navClearOfText(canvasElement, userEvent) },
}
export const EscapeCloses: Story = {
  play: async ({ canvasElement, userEvent, args }) => {
    await bodyOf(canvasElement).findByRole('dialog')
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
  },
}
export const CloseButton: Story = {
  play: async ({ canvasElement, userEvent, args }) => {
    await clickBtn(bodyOf(canvasElement), userEvent, 'Close Rewind')
    await expect(args.onClose).toHaveBeenCalledOnce()
  },
}
export const QuietYear: Story = {
  args: { stats: activityFor('2026-01-01', '2026-12-31', 'untracked') },
  play: async ({ canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await b.findByText('Your 2026')
    await userEvent.keyboard('{ArrowRight}')
    await expect(b.getByText('Your 2026')).toBeVisible()
    await expect(canvasElement.ownerDocument.body.querySelector('.rewind-summary-grid')).toBeNull()
    await noRole(b, 'button', 'Pause Rewind')
  },
}
