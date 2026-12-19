import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { bodyOf, type Scope } from '../../../.storybook/storyHelpers'
import { TipLayer } from './TipLayer'
import { Tooltip } from './Tooltip'

type TipUser = { hover: (el: Element) => Promise<void>; unhover: (el: Element) => Promise<void>; tab: () => Promise<void>; keyboard: (k: string) => Promise<void> }
const tipOf = (el: HTMLElement) => bodyOf(el).findByRole('tooltip', { hidden: true })
const hoverBtn = async (c: Scope, u: TipUser, name: string) => { const b = await c.findByRole('button', { name }); await u.hover(b); return b }
const hasText = (el: Element, text: string, opts?: { timeout?: number }) => waitFor(() => expect(el).toHaveTextContent(text), opts)
const pastTheDelay = () => new Promise((r) => setTimeout(r, 500))
const DATE_TIP = 'Tuesday 9 December 2026, 14:02'
const CH_TIP = 'Chapter 142 of 143, downloaded from MangaDex'
const LONG_TITLE = 'A Title Too Long For Its Column'

const delayed = () => (
  <div style={{ display: 'flex', gap: 16, paddingTop: 80 }}>
    <button type="button" data-tip="Mark as read">Mark</button>
    <button type="button" data-tip={DATE_TIP} data-tip-delay={300}>4m ago</button>
    <button type="button">No tip</button>
  </div>
)
const mixed = () => (
  <div style={{ display: 'flex', flexDirection: 'column', alignItems: 'flex-start', gap: 12, paddingTop: 80 }}>
    <Tooltip label="Switch on for chapters you want. They count toward the series total and can be downloaded."><button type="button">Wanted</button></Tooltip>
    <button type="button" data-tip="All 17 chapters wanted">Volume 1</button>
    <Tooltip label="Contained in a volume file" position="right"><span tabIndex={0}>Vol. 1</span></Tooltip>
  </div>
)

const meta = {
  component: TipLayer, tags: ['ai-generated'], parameters: { layout: 'padded' },
  render: () => (
    <div style={{ display: 'flex', gap: 16, paddingTop: 80 }}>
      <button type="button" data-tip="Mark as read">Mark</button>
      <button type="button" data-tip={CH_TIP}>Chapter 142</button>
      <a href="#a-long-title" data-tip={LONG_TITLE}>{LONG_TITLE}</a>
      <button type="button">No tip</button>
    </div>
  ),
} satisfies Meta<typeof TipLayer>

export default meta
type Story = StoryObj<typeof meta>
const tipStory = (
  fn: (ctx: { canvas: Scope; tip: HTMLElement; userEvent: TipUser; canvasElement: HTMLElement }) => Promise<void>,
  render?: Story['render'],
): Story => ({
  ...(render && { render }),
  play: async ({ canvas, canvasElement, userEvent }) => fn({ canvas, tip: await tipOf(canvasElement), userEvent, canvasElement }),
})

export const OnHover: Story = tipStory(async ({ canvas, tip, userEvent }) => {
  await waitFor(() => expect(tip).toHaveAttribute('aria-hidden', 'true'))
  const mark = await hoverBtn(canvas, userEvent, 'Mark')
  await waitFor(() => expect(tip).toHaveAttribute('data-open'))
  await hasText(tip, 'Mark as read')
  await userEvent.unhover(mark)
  await hoverBtn(canvas, userEvent, 'No tip')
  await waitFor(() => expect(tip).not.toHaveAttribute('data-open'))
})
export const OnKeyboardFocus: Story = tipStory(async ({ canvas, tip, userEvent }) => {
  await userEvent.tab()
  await waitFor(() => expect(canvas.getByRole('button', { name: 'Mark' })).toHaveFocus())
  await waitFor(() => expect(tip).toHaveAttribute('data-open'))
  await userEvent.tab()
  await hasText(tip, CH_TIP)
  await expect(canvas.getByRole('button', { name: 'Chapter 142' })).toHaveAccessibleDescription(CH_TIP)
})
export const RepeatedTitleNotDescribed: Story = tipStory(async ({ canvas, tip, userEvent }) => {
  const link = canvas.getByRole('link', { name: LONG_TITLE })
  await userEvent.tab(); await userEvent.tab(); await userEvent.tab()
  await hasText(tip, LONG_TITLE)
  await expect(link).toHaveFocus(); await expect(link).not.toHaveAttribute('aria-describedby')
})
export const DelayedShowsAfterItsWait: Story = tipStory(async ({ canvas, tip, userEvent, canvasElement }) => {
  await waitFor(() => expect(tip).toHaveAttribute('aria-hidden', 'true'))
  ;(canvasElement.ownerDocument.activeElement as HTMLElement | null)?.blur?.()
  await hoverBtn(canvas, userEvent, 'No tip'); await hoverBtn(canvas, userEvent, '4m ago')
  await expect(tip).not.toHaveAttribute('data-open')
  await hasText(tip, DATE_TIP); await expect(tip).toHaveAttribute('data-open')
}, delayed)
export const EscapeCancelsAPendingTip: Story = tipStory(async ({ canvas, tip, userEvent }) => {
  await hoverBtn(canvas, userEvent, '4m ago'); await userEvent.keyboard('{Escape}')
  await pastTheDelay(); await expect(tip).not.toHaveAttribute('data-open')
}, delayed)
export const LeavingTheWindowCancelsAPendingTip: Story = tipStory(async ({ canvas, tip, userEvent }) => {
  const target = await hoverBtn(canvas, userEvent, '4m ago')
  target.dispatchEvent(new PointerEvent('pointerout', { bubbles: true, relatedTarget: null }))
  await pastTheDelay(); await expect(tip).not.toHaveAttribute('data-open')
}, delayed)
export const CrossingAndBackEndsOnTheOpenTip: Story = tipStory(async ({ canvas, tip, userEvent }) => {
  const mark = await hoverBtn(canvas, userEvent, 'Mark')
  await hasText(tip, 'Mark as read')
  await hoverBtn(canvas, userEvent, '4m ago'); await userEvent.hover(mark)
  await pastTheDelay()
  await expect(tip).toHaveTextContent('Mark as read'); await expect(tip).toHaveAttribute('data-open')
}, delayed)
export const MovingOnSkipsTheDelay: Story = tipStory(async ({ canvas, tip, userEvent }) => {
  await hoverBtn(canvas, userEvent, 'Mark'); await hasText(tip, 'Mark as read')
  await hoverBtn(canvas, userEvent, '4m ago'); await hasText(tip, DATE_TIP, { timeout: 200 })
}, delayed)
export const OneBubbleForEveryKindOfTip: Story = tipStory(async ({ canvas, tip, userEvent, canvasElement }) => {
  await userEvent.hover(canvas.getByRole('button', { name: 'Wanted' })); await hasText(tip, 'Switch on for chapters you want.')
  await userEvent.hover(canvas.getByRole('button', { name: 'Volume 1' })); await hasText(tip, 'All 17 chapters wanted')
  await userEvent.hover(canvas.getByText('Vol. 1'))
  await waitFor(() => expect(tip).toHaveAttribute('data-side', 'right'))
  await expect(tip).toHaveTextContent('Contained in a volume file')
  await expect(bodyOf(canvasElement).getAllByRole('tooltip', { hidden: true })).toHaveLength(1)
}, mixed)
export const ControlledTipShowsWithoutHover: Story = tipStory(
  async ({ tip }) => { await waitFor(() => expect(tip).toHaveAttribute('data-open')); await expect(tip).toHaveTextContent('Copied') },
  () => <div style={{ paddingTop: 80 }}><Tooltip label="Copied" opened events={{ hover: false, focus: false, touch: false }}><button type="button">Copy</button></Tooltip></div>,
)
