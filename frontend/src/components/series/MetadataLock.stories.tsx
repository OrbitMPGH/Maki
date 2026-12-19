import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { bodyOf, textPlay } from '../../../.storybook/storyHelpers'
import { MetadataLock } from './MetadataLock'

const meta = { component: MetadataLock, tags: ['ai-generated'], parameters: { layout: 'padded' } } satisfies Meta<typeof MetadataLock>
export default meta
type Story = StoryObj<typeof meta>

export const Icon: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const lock = await canvas.findByRole('img', { name: 'Set by hand. Metadata refreshes leave it alone.' })
    await userEvent.tab(); await expect(lock).toHaveFocus()
    await expect(await bodyOf(canvasElement).findByRole('tooltip')).toHaveTextContent('Set by hand.')
  },
}
export const Label: Story = { args: { label: true }, play: textPlay('Set by hand') }
