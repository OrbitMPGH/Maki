import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { CompleteHint } from './CompleteHint'

const meta = {
  component: CompleteHint,
  tags: ['ai-generated'],
  args: { leftOut: 3, onComplete: fn(), onDismiss: fn() },
} satisfies Meta<typeof CompleteHint>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await expect(
      await canvas.findByText("You've read every chapter you kept. 3 chapters were left out. Done with this series?"),
    ).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Mark completed' }))
    await waitFor(() => expect(args.onComplete).toHaveBeenCalledOnce())
  },
}

export const NotYet: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Not yet' }))
    await waitFor(() => expect(args.onDismiss).toHaveBeenCalledOnce())
  },
}

export const NothingLeftOut: Story = {
  args: { leftOut: 0 },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("You've read every chapter. Done with this series?")).toBeVisible()
  },
}

/** On a phone the sentence wraps beside its icon, and the dismiss wraps with the action, never alone. */
export const Phone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvasElement, canvas }) => {
    const action = await canvas.findByRole('button', { name: 'Mark completed' })
    const dismiss = await canvas.findByRole('button', { name: 'Not yet' })
    await expect(dismiss.parentElement).toBe(action.parentElement?.closest('.note-action'))
    // Same row: the dismiss never drops below the action on its own.
    const a = action.getBoundingClientRect()
    const d = dismiss.getBoundingClientRect()
    await expect(Math.abs((a.top + a.bottom) / 2 - (d.top + d.bottom) / 2)).toBeLessThanOrEqual(4)
    await expect(d.left).toBeGreaterThan(a.left)
    const icon = canvasElement.querySelector('.note-icon')!.getBoundingClientRect()
    const body = canvasElement.querySelector('.note-body')!.getBoundingClientRect()
    await expect(icon.top).toBeGreaterThanOrEqual(body.top)
    await expect(icon.bottom).toBeLessThanOrEqual(body.bottom)
  },
}
