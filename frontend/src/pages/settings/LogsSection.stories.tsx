import type { Meta, StoryObj } from '@storybook/react-vite'
import { http, HttpResponse } from 'msw'
import { expect, waitFor, within } from 'storybook/test'
import { api } from '../../../.storybook/mocks/api'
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
  play: async ({ canvas, canvasElement, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Files to keep' })).toHaveValue('7'))
    await waitFor(() => expect(canvasElement.querySelector('.mono-value')).toHaveTextContent('/config/logs'))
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
    await userEvent.click(await dialog.findByRole('button', { name: 'Show details' }))
    await expect(await dialog.findByText(/not enough space on the disk/)).toBeVisible()
    await expect(await dialog.findByText('4 lines')).toBeVisible()
  },
}

/** A first load that failed does not stop the live view: the next poll loads the newest lines. */
export const ViewerRecoversFromAFailedFirstLoad: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/logs/live'), () => HttpResponse.json({ error: 'Busy' }, { status: 500 }), { once: true })),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Open log viewer' }))
    const dialog = within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Logs' }))
    await expect(await dialog.findByText('Maki 0.40.0 started', {}, { timeout: 8000 })).toBeVisible()
  },
}
