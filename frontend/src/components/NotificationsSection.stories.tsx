import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../.storybook/mocks/settings'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { NotificationsSection } from './NotificationsSection'

const meta = {
  component: NotificationsSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 980 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof NotificationsSection>

export default meta
type Story = StoryObj<typeof meta>

async function dialogOf(canvasElement: HTMLElement) {
  const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
  await waitFor(() => expect(dialog).toBeVisible())
  return within(dialog)
}

const rowOf = (canvas: ReturnType<typeof within>, name: RegExp) => canvas.findByRole('button', { name })
/** A row opens in place, with its fields under it. */
async function openConnection(canvas: ReturnType<typeof within>, userEvent: { click: (element: Element) => Promise<void> }, name: RegExp) {
  const row = await rowOf(canvas, name)
  await userEvent.click(row)
  return within(row.closest('.settings-row') as HTMLElement)
}

export const Connections: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Reading room Discord')).toBeVisible()
    await expect(await canvas.findByText('Phone alerts')).toBeVisible()
    await expect(await canvas.findByText('Home Assistant')).toBeVisible()
    await expect(await rowOf(canvas, /^Reading room Discord.*Sent (today|yesterday)/)).toBeVisible()
    await expect(await rowOf(canvas, /^Retired channel.*Off/)).toBeVisible()
    // Nothing was sent to it yet, which is no state to show.
    await expect((await rowOf(canvas, /^Home Assistant/)).textContent).not.toMatch(/Sent|Not tested/)
  },
}

export const FailingConnectionShowsItsError: Story = {
  play: async ({ canvas }) => {
    await canvas.findByText('Phone alerts')
    const row = (await canvas.findByText('Phone alerts')).closest('.settings-row') as HTMLElement
    await expect(await within(row).findByText("Couldn't send")).toBeVisible()
    await expect(await within(row).findByText(/4 misses in a row/)).toBeVisible()
    await expect(await within(row).findByText('Favourites')).toBeVisible()
  },
}

export const Empty: Story = {
  parameters: { msw: settingsMsw(http.get(api('/notifications'), () => HttpResponse.json([]))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No connections yet')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: settingsMsw(http.get(api('/notifications'), () => neverResolve())) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Add notification' })).toBeVisible()
    await expect(canvas.queryByText('No connections yet')).toBeNull()
  },
}

export const LoadFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/notifications'), () => failWith(500))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load notification connections")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(canvas.queryByText('No connections yet')).toBeNull()
  },
}

export const EditConnection: Story = {
  play: async ({ canvas, userEvent }) => {
    const dialog = await openConnection(canvas, userEvent, /^Reading room Discord/)
    await waitFor(() => expect(dialog.getByRole('textbox', { name: 'Name' })).toHaveValue('Reading room Discord'))
    await waitFor(() => expect(dialog.getByRole('switch', { name: /^Chapter downloaded/ })).toBeChecked())
    await waitFor(() => expect(dialog.getByRole('switch', { name: /^Series added/ })).not.toBeChecked())
  },
}

export const AddConnectionNeedsRequiredFields: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByText('Reading room Discord')
    await userEvent.click(await canvas.findByRole('button', { name: 'Add notification' }))
    const dialog = await dialogOf(canvasElement)
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Save' })).toBeDisabled())
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Test' })).toBeDisabled())
    await userEvent.type(await dialog.findByRole('textbox', { name: 'Name' }), 'Weekend digest')
    await userEvent.type(await dialog.findByRole('textbox', { name: 'Webhook URL' }), 'https://discord.com/api/webhooks/1/abc')
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Save' })).toBeEnabled())
  },
}

export const AddConnectionTestAndSave: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByText('Reading room Discord')
    await userEvent.click(await canvas.findByRole('button', { name: 'Add notification' }))
    const dialog = await dialogOf(canvasElement)
    await userEvent.type(await dialog.findByRole('textbox', { name: 'Name' }), 'Weekend digest')
    await userEvent.type(await dialog.findByRole('textbox', { name: 'Webhook URL' }), 'https://discord.com/api/webhooks/1/abc')
    await userEvent.click(await dialog.findByRole('button', { name: 'Test' }))
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Test' })).toBeEnabled())
    await userEvent.click(await dialog.findByRole('button', { name: 'Save' }))
    await waitFor(() => expect(within(canvasElement.ownerDocument.body).queryByRole('dialog')).toBeNull())
  },
}

export const TestFails: Story = {
  parameters: {
    msw: settingsMsw(http.post(api('/notifications/test'), () => HttpResponse.json({ success: false }))),
  },
  play: async ({ canvas, userEvent }) => {
    const dialog = await openConnection(canvas, userEvent, /^Reading room Discord/)
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Test' })).toBeEnabled())
    await userEvent.click(await dialog.findByRole('button', { name: 'Test' }))
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Test' })).toBeEnabled())
  },
}

export const DeleteConnectionConfirm: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const row = await openConnection(canvas, userEvent, /^Home Assistant/)
    await userEvent.click(await row.findByRole('button', { name: 'Delete connection' }))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByText('Delete Home Assistant?')).toBeVisible()
    await expect(await dialog.findByText("Nothing is sent to it any more. This can't be undone.")).toBeVisible()
  },
}

/** Typed, closed by its own header and opened again: it is still there, and the row says it waits. */
export const TypedInAClosedRow: Story = {
  play: async ({ canvas, userEvent }) => {
    const row = await openConnection(canvas, userEvent, /^Reading room Discord/)
    await userEvent.type(await row.findByRole('textbox', { name: 'Name' }), ' 2')
    await userEvent.click(await rowOf(canvas, /^Reading room Discord/))
    const closed = await rowOf(canvas, /^Reading room Discord.*Not saved/)
    await userEvent.click(closed)
    await waitFor(() => expect(row.getByRole('textbox', { name: 'Name' })).toHaveValue('Reading room Discord 2'))
    await userEvent.click(row.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(closed).toHaveAttribute('aria-expanded', 'false'))
  },
}

export const NewOneAsksBeforeItCloses: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByText('Reading room Discord')
    await userEvent.click(await canvas.findByRole('button', { name: 'Add notification' }))
    const dialog = await dialogOf(canvasElement)
    await userEvent.type(await dialog.findByRole('textbox', { name: 'Name' }), 'Weekend digest')
    await userEvent.keyboard('{Escape}')
    await expect(await within(canvasElement.ownerDocument.body).findByText('Discard what you typed?')).toBeVisible()
  },
}
