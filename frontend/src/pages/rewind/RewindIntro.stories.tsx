import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { activityFor } from '../../../.storybook/mocks/insights'
import { formatNumber } from '../../format'
import { RewindIntro } from './RewindIntro'

const richStats = activityFor('2026-01-01', '2026-12-31', 'rich')
const escape = (text: string) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
/** The live region's text for the chapters slide: the final count, then its noun after a space. */
const chaptersSpoken = () =>
  new RegExp(`^Slide 2 of \\d+\\. ${escape(formatNumber(richStats.totals.chaptersRead))} chapters read\\.`)

/** Under the test runner the OS asks for reduced motion; this story's render runs with it off. */
function withMotion() {
  const realMatchMedia = window.matchMedia.bind(window)
  window.matchMedia = (query: string) => {
    const list = realMatchMedia(query)
    if (query === '(prefers-reduced-motion: reduce)') {
      return { ...list, matches: false, addEventListener: () => {}, removeEventListener: () => {} } as MediaQueryList
    }
    return list
  }
  return () => {
    window.matchMedia = realMatchMedia
  }
}

const meta = {
  component: RewindIntro,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: {
    stats: richStats,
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
    await waitFor(() => expect(body.getByText(chaptersSpoken())).toBeInTheDocument())
    previous.focus()
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(body.getByText('Your 2026')).toBeVisible(), { timeout: 4000 })
    await expect(previous).toHaveFocus()
  },
}

/**
 * With motion on, the big figure counts up from 0 when its slide opens, and the announcement still
 * says the final number. On the last slide Pause goes away, and focus moves to Close.
 */
export const SlideAnnouncementWithMotion: Story = {
  beforeEach: withMotion,
  parameters: { realMotion: true },
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await body.findByText('Your 2026')
    const pause = await body.findByRole('button', { name: 'Pause Rewind' })
    await userEvent.click(pause)
    await userEvent.keyboard('{ArrowRight}')
    await waitFor(() => expect(body.getByText(chaptersSpoken())).toBeInTheDocument())
    const next = body.getByRole('button', { name: 'Next slide' })
    while (next.getAttribute('aria-disabled') !== 'true') {
      body.getByRole('button', { name: /Pause Rewind|Resume Rewind/ }).focus()
      await userEvent.keyboard('{ArrowRight}')
    }
    await waitFor(() => expect(body.getByRole('button', { name: 'Close Rewind' })).toHaveFocus())
  },
}

/** Every slide's text and the corner controls stay clear of Previous and Next. */
async function navClearOfText(canvasElement: HTMLElement, userEvent: { click: (el: Element) => Promise<void> }) {
  const doc = canvasElement.ownerDocument
  const body = within(doc.body)
  await body.findByText('Your 2026')
  const overlaps = (a: DOMRect, b: DOMRect) =>
    a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom
  const next = body.getByRole('button', { name: 'Next slide' })
  for (;;) {
    const navs = [...doc.querySelectorAll('.rewind-nav')].map((n) => n.getBoundingClientRect())
    // The glyphs themselves, not their block boxes, which can run past the text.
    const walker = doc.createTreeWalker(doc.querySelector('.rewind-slide')!, NodeFilter.SHOW_TEXT)
    const boxes: [string, DOMRect][] = []
    for (let n = walker.nextNode(); n; n = walker.nextNode()) {
      if (!n.textContent?.trim()) continue
      const range = doc.createRange()
      range.selectNodeContents(n)
      boxes.push([n.textContent, range.getBoundingClientRect()])
    }
    for (const button of doc.querySelectorAll('.rewind-controls button')) {
      boxes.push([button.getAttribute('aria-label') ?? '', button.getBoundingClientRect()])
    }
    for (const [label, box] of boxes) {
      if (box.width === 0) continue
      for (const nav of navs) await expect(overlaps(nav, box), label).toBe(false)
    }
    if (next.getAttribute('aria-disabled') === 'true') break
    await userEvent.click(next)
  }
}

export const NavClearOfTextOnPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile2' } },
  globals: { viewport: { value: 'mobile2', isRotated: false } },
  play: async ({ canvasElement, userEvent }) => navClearOfText(canvasElement, userEvent),
}

export const NavClearOfTextAtNarrowDesktop: Story = {
  parameters: {
    viewport: {
      options: { narrow640: { name: 'Narrow 640', styles: { width: '640px', height: '720px' }, type: 'tablet' } },
    },
  },
  globals: { viewport: { value: 'narrow640', isRotated: false } },
  play: async ({ canvasElement, userEvent }) => {
    await expect(window.innerWidth).toBe(640)
    await navClearOfText(canvasElement, userEvent)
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
    await waitFor(() => expect(args.onClose).toHaveBeenCalledOnce())
  },
}

/** Back closes it like Escape does. Until it has faded out it stays on top and takes the keys. */
export const BackCloses: Story = {
  play: async ({ canvasElement, userEvent, args }) => {
    const win = canvasElement.ownerDocument.defaultView!
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog')
    await waitFor(() => expect(win.history.state?.modal).toBeTruthy())
    const pageKeys = fn()
    win.addEventListener('keydown', pageKeys)
    try {
      win.history.back()
      await waitFor(() => expect(Number(getComputedStyle(dialog).opacity)).toBeLessThan(1))
      await expect(args.onClose).not.toHaveBeenCalled()
      const box = dialog.getBoundingClientRect()
      await expect(dialog.contains(canvasElement.ownerDocument.elementFromPoint(box.width / 2, box.height / 2))).toBe(true)
      await userEvent.keyboard('/')
      await expect(pageKeys).not.toHaveBeenCalled()
      await waitFor(() => expect(args.onClose).toHaveBeenCalledOnce())
    } finally {
      win.removeEventListener('keydown', pageKeys)
    }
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
