import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { LogsSection } from './LogsSection'

const meta = {
  component: LogsSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 860 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof LogsSection>

export default meta
type Story = StoryObj<typeof meta>

export const Card: Story = {
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Files to keep' })).toHaveValue('7'))
    await expect(await canvas.findByText('/config/logs')).toBeVisible()
    await userEvent.clear(canvas.getByRole('textbox', { name: 'Files to keep' }))
    await userEvent.type(canvas.getByRole('textbox', { name: 'Files to keep' }), '14')
    await expect(await canvas.findByRole('button', { name: 'Save' })).toBeVisible()
  },
}

export const Viewer: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Open log viewer' }))
    const dialog = within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Logs' }))
    await expect(await dialog.findByText('Maki 0.40.0 started')).toBeVisible()
    await userEvent.click(await dialog.findByRole('button', { name: 'Show exception' }))
    await expect(await dialog.findByText(/not enough space on the disk/)).toBeVisible()
    await expect(await dialog.findByText('4 lines')).toBeVisible()
  },
}
