import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { inboxPrefs, pushPrefs } from '../../../.storybook/mocks/settings/data'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { expectSavedAtOnce, recordServer } from '../../../.storybook/mocks/record'
import type { InboxPrefs } from '../../api/inbox'
import { NotificationPrefsSection } from './NotificationPrefsSection'

function statefulPrefs() {
  let inbox = { ...inboxPrefs, types: { ...inboxPrefs.types } }
  let push = { ...pushPrefs, types: [...pushPrefs.types] }
  return settingsMsw(
    http.get(api('/inbox/prefs'), () => HttpResponse.json(inbox)),
    http.put(api('/inbox/prefs'), async ({ request }) => {
      const body = (await request.json()) as { types?: Record<string, boolean>; toasts?: boolean; seriesDefault?: string }
      inbox = {
        ...inbox,
        ...body,
        types: { ...inbox.types, ...(body.types ?? {}) },
      }
      return HttpResponse.json(inbox)
    }),
    http.get(api('/push/prefs'), () => HttpResponse.json(push)),
    http.put(api('/push/prefs'), async ({ request }) => {
      const body = (await request.json()) as { types?: string[] }
      push = { ...push, ...(body.types ? { types: [...body.types] } : {}) }
      return HttpResponse.json(push)
    }),
  )
}

const meta = {
  component: NotificationPrefsSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 760 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof NotificationPrefsSection>

export default meta
type Story = StoryObj<typeof meta>

type Canvas = ReturnType<typeof within>
type User = { click: (element: Element) => Promise<void> }

// The event table opens in a modal from the card; the checks after this query inside it.
async function openEvents(canvas: Canvas, userEvent: User) {
  await userEvent.click(await canvas.findByRole('button', { name: /^Events/ }))
  return within(await within(document.body).findByRole('dialog', { name: 'Notification events' }))
}

export const Admin: Story = {
  play: async ({ canvas, userEvent }) => {
    const events = await openEvents(canvas, userEvent)
    await expect(await events.findByRole('checkbox', { name: 'Health issue in the bell' })).toBeInTheDocument()
    // Two columns of whole categories, side by side at this width.
    const columns = document.querySelector('.notify-columns')!
    await expect(columns.children).toHaveLength(2)
    await expect(getComputedStyle(columns).gridTemplateColumns.split(' ')).toHaveLength(2)
    await waitFor(() => expect(events.getByRole('checkbox', { name: 'New chapters available in the bell' })).toBeChecked())
    await waitFor(() =>
      expect(events.getByRole('checkbox', { name: 'Chapters downloaded automatically in the bell' })).not.toBeChecked(),
    )
    await waitFor(() =>
      expect(events.getByRole('checkbox', { name: 'New chapters available as a push notification' })).toBeChecked(),
    )
  },
}

/** The row counts what each channel delivers; the table itself is in the modal. */
export const Summary: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Events Bell \d+ of \d+, push \d+$/ })).toBeVisible()
    await expect(canvas.queryByRole('checkbox', { name: 'New chapters available in the bell' })).toBeNull()
  },
}

const inbox = recordServer<InboxPrefs>('/inbox/prefs', { ...inboxPrefs, toasts: false, seriesDefault: 'Reading' })

export const SavesAtOnce: Story = {
  parameters: { msw: settingsMsw(...inbox.handlers) },
  beforeEach: inbox.reset,
  play: async ({ canvas, userEvent }) => {
    const popup = await canvas.findByRole('switch', { name: 'Popup in Maki' })
    await expectSavedAtOnce({ canvas, userEvent }, inbox, () => userEvent.click(popup), { toasts: true })
    const every = canvas.getByRole('radio', { name: 'Every series' })
    await userEvent.click(every)
    await waitFor(() => expect(inbox.stored().seriesDefault).toBe('All'))
    await expect(inbox.stored().toasts).toBe(false)
  },
}

export const Reader: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas, userEvent }) => {
    const events = await openEvents(canvas, userEvent)
    await expect(await events.findByRole('checkbox', { name: 'New chapters available in the bell' })).toBeInTheDocument()
    await expect(events.queryByRole('checkbox', { name: 'Health issue in the bell' })).toBeNull()
    await expect(events.queryByRole('checkbox', { name: 'Update available as a push notification' })).toBeNull()
  },
}

export const ToggleABellEvent: Story = {
  parameters: { msw: statefulPrefs() },
  play: async ({ canvas, userEvent }) => {
    const events = await openEvents(canvas, userEvent)
    const toggle = await events.findByRole('checkbox', { name: 'Level up in the bell' })
    await waitFor(() => expect(toggle).toBeChecked())
    await userEvent.click(toggle)
    await waitFor(() => expect(toggle).not.toBeChecked())
  },
}

/** Push and bell are separate columns: pushing an event does not touch its bell choice. */
export const TogglePushForAnEvent: Story = {
  parameters: { msw: statefulPrefs() },
  play: async ({ canvas, userEvent }) => {
    const events = await openEvents(canvas, userEvent)
    const push = await events.findByRole('checkbox', { name: 'Level up as a push notification' })
    await waitFor(() => expect(push).toBeEnabled())
    await waitFor(() => expect(push).not.toBeChecked())
    await userEvent.click(push)
    await waitFor(() => expect(push).toBeChecked())
    await expect(events.getByRole('checkbox', { name: 'Level up in the bell' })).toBeChecked()
  },
}

/** The server only pushes rows it wrote to the bell, so Push is off and locked while Bell is off. */
export const PushNeedsTheBell: Story = {
  parameters: { msw: statefulPrefs() },
  play: async ({ canvas, userEvent }) => {
    const events = await openEvents(canvas, userEvent)
    const bell = await events.findByRole('checkbox', { name: 'New chapters available in the bell' })
    const push = events.getByRole('checkbox', { name: 'New chapters available as a push notification' })
    await waitFor(() => expect(push).toBeChecked())
    await userEvent.click(bell)
    await waitFor(() => {
      expect(push).toBeDisabled()
      expect(push).not.toBeChecked()
    })
  },
}

export const SeriesDefaultReading: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/inbox/prefs'), () =>
        HttpResponse.json({ types: {}, toasts: false, seriesDefault: 'Reading' }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('switch', { name: 'Popup in Maki' })).not.toBeChecked())
  },
}

export const Loading: Story = {
  parameters: { msw: settingsMsw(http.get(api('/inbox/prefs'), () => neverResolve())) },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('heading', { name: 'Notifications' })).toBeVisible()
    await expect(canvasElement.querySelector('[aria-busy]')).not.toBeNull()
    await expect(canvas.queryByRole('switch')).toBeNull()
  },
}

export const LoadFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/inbox/prefs'), () => failWith(500))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load your notification settings")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}
