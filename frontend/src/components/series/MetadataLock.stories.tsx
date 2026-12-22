import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, within } from 'storybook/test'
import { MetadataLock } from './MetadataLock'

const meta = {
  component: MetadataLock,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
} satisfies Meta<typeof MetadataLock>

export default meta
type Story = StoryObj<typeof meta>

/** The icon alone is a named, focusable image, so keyboard users get its tooltip too. */
export const Icon: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const lock = await canvas.findByRole('img', { name: 'Set by hand. Metadata refreshes leave it alone.' })
    await userEvent.tab()
    await expect(lock).toHaveFocus()
    await expect(await within(canvasElement.ownerDocument.body).findByRole('tooltip')).toHaveTextContent('Set by hand.')
  },
}

export const Label: Story = {
  args: { label: true },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Set by hand')).toBeVisible()
  },
}
