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
    await expect(await canvas.findByText('Files to keep is not saved')).toBeVisible()
  },
}

/** The switch is stored at once; the number beside it waits, and Discard leaves the switch alone. */
export const BothKinds: Story = {
  play: async ({ canvas, userEvent }) => {
    const files = await canvas.findByRole('textbox', { name: 'Files to keep' })
    await userEvent.clear(files)
    await userEvent.type(files, '14')
    const access = canvas.getByRole('switch', { name: 'Access log' })
    await userEvent.click(access)
    await expect(await canvas.findByText('Waits for a restart')).toBeVisible()
    await expect(canvas.getByText('Files to keep is not saved')).toBeVisible()
    await expect(files).toHaveValue('14')
    await userEvent.click(canvas.getByRole('button', { name: 'Discard' }))
    await waitFor(() => expect(files).toHaveValue('7'))
    await expect(access).toBeChecked()
    await expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull()
  },
}

/** What the server holds: a save that sends back something older would undo the one before it. */
let storedLogs: Record<string, unknown> = {}

/** Two rows changed at once each keep their value, though both write the whole record. */
export const RowsDoNotUndoEachOther: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/logs/settings'), () => HttpResponse.json(storedLogs)),
      http.put(api('/logs/settings'), async ({ request }) => {
        storedLogs = (await request.json()) as Record<string, unknown>
        return HttpResponse.json(storedLogs)
      }),
    ),
  },
  beforeEach: () => {
    storedLogs = {
      level: 'Information',
      httpRequests: 'Minimal',
      slowRequestMs: 1000,
      fileSizeMb: 20,
      retainedFiles: 7,
      accessLog: false,
      accessLogRunning: false,
      logDir: '/config/logs',
    }
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('switch', { name: 'Access log' }))
    await userEvent.click(canvas.getByRole('combobox', { name: 'Log level' }))
    await userEvent.click(await within(canvasElement.ownerDocument.body).findByRole('option', { name: 'Debug' }))
    await waitFor(() => expect(canvas.getAllByText('Saved')).toHaveLength(2))
    await expect(canvas.getByRole('switch', { name: 'Access log' })).toBeChecked()
    await expect(canvas.getByRole('combobox', { name: 'Log level' })).toHaveValue('Debug')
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
