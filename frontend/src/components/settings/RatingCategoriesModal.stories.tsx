import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, within } from 'storybook/test'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { RatingCategoriesModal } from './RatingCategoriesModal'

const meta = {
  component: RatingCategoriesModal,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn() },
  parameters: { msw: settingsMsw() },
} satisfies Meta<typeof RatingCategoriesModal>

export default meta
type Story = StoryObj<typeof meta>

/** Changes save as they are made, so the footer only counts what is on and closes. */
export const Default: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const modal = within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Breakdown categories' }))
    await expect(await modal.findByText(/^\d+ of 8 on$/)).toBeVisible()
    await userEvent.click(modal.getByRole('button', { name: 'Done' }))
    await expect(args.onClose).toHaveBeenCalled()
  },
}
