import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { clickBtn, dialogOf, seeText } from '../../../.storybook/storyHelpers'
import { RatingCategoriesModal } from './RatingCategoriesModal'

const meta = {
  component: RatingCategoriesModal,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn() },
  parameters: { msw: settingsMsw() },
} satisfies Meta<typeof RatingCategoriesModal>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const m = await dialogOf('Breakdown categories', canvasElement)
    await seeText(m, /^\d+ of 8 on$/)
    await clickBtn(m, userEvent, 'Done')
    await expect(args.onClose).toHaveBeenCalled()
  },
}
