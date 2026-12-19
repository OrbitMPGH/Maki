import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { calledTimes, clickBtn, phoneViewport, seeText, textPlay } from '../../../.storybook/storyHelpers'
import { CompleteHint } from './CompleteHint'

const meta = { component: CompleteHint, tags: ['ai-generated'], args: { leftOut: 3, onComplete: fn(), onDismiss: fn() } } satisfies Meta<typeof CompleteHint>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await seeText(canvas, "You've read every chapter you kept. 3 chapters were left out. Done with this series?")
    await clickBtn(canvas, userEvent, 'Mark completed'); await calledTimes(args.onComplete, 1)
  },
}
export const NotYet: Story = { play: async ({ args, canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Not yet'); await calledTimes(args.onDismiss, 1) } }
export const NothingLeftOut: Story = { args: { leftOut: 0 }, play: textPlay("You've read every chapter. Done with this series?") }
export const Phone: Story = {
  globals: phoneViewport.globals,
  play: async ({ canvasElement, canvas }) => {
    const [action, dismiss] = [await canvas.findByRole('button', { name: 'Mark completed' }), await canvas.findByRole('button', { name: 'Not yet' })]
    await expect(dismiss.parentElement).toBe(action.parentElement?.closest('.note-action'))
    const [a, d, icon, body] = [action, dismiss, canvasElement.querySelector('.note-icon')!, canvasElement.querySelector('.note-body')!].map((el) => el.getBoundingClientRect())
    await expect(Math.abs((a.top + a.bottom) / 2 - (d.top + d.bottom) / 2)).toBeLessThanOrEqual(4)
    await expect(d.left).toBeGreaterThan(a.left)
    await expect(icon.top).toBeGreaterThanOrEqual(body.top)
    await expect(icon.bottom).toBeLessThanOrEqual(body.bottom)
  },
}
