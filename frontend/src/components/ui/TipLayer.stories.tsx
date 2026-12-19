import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { TipLayer } from './TipLayer'
import { Tooltip } from './Tooltip'

const meta = {
  component: TipLayer,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  render: () => (
    <>
      <div style={{ display: 'flex', gap: 16, paddingTop: 80 }}>
        <button type="button" data-tip="Mark as read">
          Mark
        </button>
        <button type="button" data-tip="Chapter 142 of 143, downloaded from MangaDex">
          Chapter 142
        </button>
        <a href="#a-long-title" data-tip="A Title Too Long For Its Column">
          A Title Too Long For Its Column
        </a>
        <button type="button">No tip</button>
      </div>
    </>
  ),
} satisfies Meta<typeof TipLayer>

export default meta
type Story = StoryObj<typeof meta>

export const OnHover: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    // The bubble lives in a portal on document.body, rendered empty and hidden until a target is hovered.
    const body = within(canvasElement.ownerDocument.body)
    const tip = await body.findByRole('tooltip', { hidden: true })
    await waitFor(() => expect(tip).toHaveAttribute('aria-hidden', 'true'))
    await userEvent.hover(await canvas.findByRole('button', { name: 'Mark' }))
    await waitFor(() => expect(tip).toHaveAttribute('data-open'))
    await waitFor(() => expect(tip).toHaveTextContent('Mark as read'))
    await userEvent.unhover(await canvas.findByRole('button', { name: 'Mark' }))
    await userEvent.hover(await canvas.findByRole('button', { name: 'No tip' }))
    await waitFor(() => expect(tip).not.toHaveAttribute('data-open'))
  },
}

export const OnKeyboardFocus: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const tip = await within(canvasElement.ownerDocument.body).findByRole('tooltip', { hidden: true })
    await userEvent.tab()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Mark' })).toHaveFocus())
    await waitFor(() => expect(tip).toHaveAttribute('data-open'))
    await userEvent.tab()
    await waitFor(() => expect(tip).toHaveTextContent('Chapter 142 of 143, downloaded from MangaDex'))
    await expect(canvas.getByRole('button', { name: 'Chapter 142' })).toHaveAccessibleDescription(
      'Chapter 142 of 143, downloaded from MangaDex',
    )
  },
}

/** A tip that repeats the target's own text, as on a truncated title, shows but is not read out twice. */
export const RepeatedTitleNotDescribed: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const tip = await within(canvasElement.ownerDocument.body).findByRole('tooltip', { hidden: true })
    const link = canvas.getByRole('link', { name: 'A Title Too Long For Its Column' })
    await userEvent.tab()
    await userEvent.tab()
    await userEvent.tab()
    await waitFor(() => expect(tip).toHaveTextContent('A Title Too Long For Its Column'))
    await expect(link).toHaveFocus()
    await expect(link).not.toHaveAttribute('aria-describedby')
  },
}

const delayed = () => (
  <>
    <div style={{ display: 'flex', gap: 16, paddingTop: 80 }}>
      <button type="button" data-tip="Mark as read">
        Mark
      </button>
      <button type="button" data-tip="Tuesday 9 December 2026, 14:02" data-tip-delay={300}>
        4m ago
      </button>
      <button type="button">No tip</button>
    </div>
  </>
)

/** Longer than the 300ms delay above. */
const pastTheDelay = () => new Promise((resolve) => setTimeout(resolve, 500))

export const DelayedShowsAfterItsWait: Story = {
  render: delayed,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const tip = await within(canvasElement.ownerDocument.body).findByRole('tooltip', { hidden: true })
    await waitFor(() => expect(tip).toHaveAttribute('aria-hidden', 'true'))
    // Focus and pointer carry over from earlier stories and files. A focusout or a pointer already
    // resting on the target inside the wait would cancel the show, so start from a known place.
    ;(canvasElement.ownerDocument.activeElement as HTMLElement | null)?.blur?.()
    await userEvent.hover(await canvas.findByRole('button', { name: 'No tip' }))
    await userEvent.hover(await canvas.findByRole('button', { name: '4m ago' }))
    await expect(tip).not.toHaveAttribute('data-open')
    await waitFor(() => expect(tip).toHaveTextContent('Tuesday 9 December 2026, 14:02'))
    await expect(tip).toHaveAttribute('data-open')
  },
}

export const EscapeCancelsAPendingTip: Story = {
  render: delayed,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const tip = await within(canvasElement.ownerDocument.body).findByRole('tooltip', { hidden: true })
    await userEvent.hover(await canvas.findByRole('button', { name: '4m ago' }))
    await userEvent.keyboard('{Escape}')
    await pastTheDelay()
    await expect(tip).not.toHaveAttribute('data-open')
  },
}

export const LeavingTheWindowCancelsAPendingTip: Story = {
  render: delayed,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const tip = await within(canvasElement.ownerDocument.body).findByRole('tooltip', { hidden: true })
    const target = await canvas.findByRole('button', { name: '4m ago' })
    await userEvent.hover(target)
    // What the browser sends when the pointer leaves the page: no element to go to.
    target.dispatchEvent(new PointerEvent('pointerout', { bubbles: true, relatedTarget: null }))
    await pastTheDelay()
    await expect(tip).not.toHaveAttribute('data-open')
  },
}

/** With a tip open the bubble moves on at once, so crossing a delayed target and back ends where it began. */
export const CrossingAndBackEndsOnTheOpenTip: Story = {
  render: delayed,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const tip = await within(canvasElement.ownerDocument.body).findByRole('tooltip', { hidden: true })
    const mark = await canvas.findByRole('button', { name: 'Mark' })
    await userEvent.hover(mark)
    await waitFor(() => expect(tip).toHaveTextContent('Mark as read'))
    // Crossing the delayed target and straight back, inside the leave grace.
    await userEvent.hover(await canvas.findByRole('button', { name: '4m ago' }))
    await userEvent.hover(mark)
    await pastTheDelay()
    await expect(tip).toHaveTextContent('Mark as read')
    await expect(tip).toHaveAttribute('data-open')
  },
}

/** Moving on from an open tip skips the next one's delay: the bubble travels straight there. */
export const MovingOnSkipsTheDelay: Story = {
  render: delayed,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const tip = await within(canvasElement.ownerDocument.body).findByRole('tooltip', { hidden: true })
    await userEvent.hover(await canvas.findByRole('button', { name: 'Mark' }))
    await waitFor(() => expect(tip).toHaveTextContent('Mark as read'))
    await userEvent.hover(await canvas.findByRole('button', { name: '4m ago' }))
    await waitFor(() => expect(tip).toHaveTextContent('Tuesday 9 December 2026, 14:02'), { timeout: 200 })
  },
}

const mixed = () => (
  <div style={{ display: 'flex', flexDirection: 'column', alignItems: 'flex-start', gap: 12, paddingTop: 80 }}>
    <Tooltip label="Switch on for chapters you want. They count toward the series total and can be downloaded.">
      <button type="button">Wanted</button>
    </Tooltip>
    <button type="button" data-tip="All 17 chapters wanted">
      Volume 1
    </button>
    <Tooltip label="Contained in a volume file" position="right">
      <span tabIndex={0}>Vol. 1</span>
    </Tooltip>
  </div>
)

/** A Tooltip and a `data-tip` share the one bubble: going from one to the next moves it, never adds a second. */
export const OneBubbleForEveryKindOfTip: Story = {
  render: mixed,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const tip = await body.findByRole('tooltip', { hidden: true })
    await userEvent.hover(canvas.getByRole('button', { name: 'Wanted' }))
    await waitFor(() => expect(tip).toHaveTextContent('Switch on for chapters you want.'))
    await userEvent.hover(canvas.getByRole('button', { name: 'Volume 1' }))
    await waitFor(() => expect(tip).toHaveTextContent('All 17 chapters wanted'))
    await userEvent.hover(canvas.getByText('Vol. 1'))
    await waitFor(() => expect(tip).toHaveAttribute('data-side', 'right'))
    await expect(tip).toHaveTextContent('Contained in a volume file')
    await expect(body.getAllByRole('tooltip', { hidden: true })).toHaveLength(1)
  },
}

/** A controlled Tooltip shows with no pointer on it, and goes when its owner lets go. */
export const ControlledTipShowsWithoutHover: Story = {
  render: () => (
    <div style={{ paddingTop: 80 }}>
      <Tooltip label="Copied" opened events={{ hover: false, focus: false, touch: false }}>
        <button type="button">Copy</button>
      </Tooltip>
    </div>
  ),
  play: async ({ canvasElement }) => {
    const tip = await within(canvasElement.ownerDocument.body).findByRole('tooltip', { hidden: true })
    await waitFor(() => expect(tip).toHaveAttribute('data-open'))
    await expect(tip).toHaveTextContent('Copied')
  },
}
