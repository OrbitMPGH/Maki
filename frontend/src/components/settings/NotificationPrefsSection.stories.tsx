import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { getFail, getHang, getJson, spyJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { inboxPrefs, pushPrefs } from '../../../.storybook/mocks/settings/data'
import {
  clickBtn, dialogOf, isChecked, isDisabled, isEnabled, noRole, seeText, withMaxWidth,
  type ClickUser, type Scope,
} from '../../../.storybook/storyHelpers'
import { NotificationPrefsSection } from './NotificationPrefsSection'

function statefulPrefs() {
  let inbox = { ...inboxPrefs, types: { ...inboxPrefs.types } }
  let push = { ...pushPrefs, types: [...pushPrefs.types] }
  return settingsMsw(
    getJson('/inbox/prefs', () => inbox),
    spyJson<{ types?: Record<string, boolean>; toasts?: boolean; seriesDefault?: string }>(
      'put', '/inbox/prefs', (b) => { inbox = { ...inbox, ...b, types: { ...inbox.types, ...(b.types ?? {}) } } }, () => inbox,
    ),
    getJson('/push/prefs', () => push),
    spyJson<{ types?: string[] }>('put', '/push/prefs', (b) => { if (b.types) push = { ...push, types: [...b.types] } }, () => push),
  )
}

const meta = {
  component: NotificationPrefsSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(760)],
} satisfies Meta<typeof NotificationPrefsSection>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

async function openEvents(c: Scope, u: ClickUser) {
  await clickBtn(c, u, 'Choose events')
  return dialogOf('Notification events')
}
const eventsStory = (run: (e: Scope, ctx: PlayCtx) => Promise<void>, extra: Partial<Story> = {}): Story => ({
  ...extra,
  play: async (ctx) => run(await openEvents(ctx.canvas, ctx.userEvent), ctx),
})

export const Admin = eventsStory(async (e) => {
  await expect(await e.findByRole('checkbox', { name: 'Health issue in the bell' })).toBeInTheDocument()
  const columns = document.querySelector('.notify-columns')!
  await expect(columns.children).toHaveLength(2)
  await expect(getComputedStyle(columns).gridTemplateColumns.split(' ')).toHaveLength(2)
  await isChecked(e, 'checkbox', 'New chapters available in the bell')
  await isChecked(e, 'checkbox', 'Chapters downloaded automatically in the bell', false)
  await isChecked(e, 'checkbox', 'New chapters available as a push notification')
})
export const Summary: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, /^\d+ of \d+ events$/, /New chapters available/)
    await noRole(canvas, 'checkbox', 'New chapters available in the bell')
  },
}
export const Reader = eventsStory(async (e) => {
  await expect(await e.findByRole('checkbox', { name: 'New chapters available in the bell' })).toBeInTheDocument()
  await noRole(e, 'checkbox', 'Health issue in the bell')
  await noRole(e, 'checkbox', 'Update available as a push notification')
}, { parameters: { auth: 'reader' } })
export const ToggleABellEvent = eventsStory(async (e, { userEvent }) => {
  const toggle = await e.findByRole('checkbox', { name: 'Level up in the bell' })
  await waitFor(() => expect(toggle).toBeChecked())
  await userEvent.click(toggle)
  await waitFor(() => expect(toggle).not.toBeChecked())
}, { parameters: { msw: statefulPrefs() } })
export const TogglePushForAnEvent = eventsStory(async (e, { userEvent }) => {
  const name = 'Level up as a push notification'
  const push = await e.findByRole('checkbox', { name })
  await isEnabled(e, 'checkbox', name)
  await isChecked(e, 'checkbox', name, false)
  await userEvent.click(push)
  await isChecked(e, 'checkbox', name)
  await expect(e.getByRole('checkbox', { name: 'Level up in the bell' })).toBeChecked()
}, { parameters: { msw: statefulPrefs() } })
export const PushNeedsTheBell = eventsStory(async (e, { userEvent }) => {
  const bell = await e.findByRole('checkbox', { name: 'New chapters available in the bell' })
  const pushName = 'New chapters available as a push notification'
  await isChecked(e, 'checkbox', pushName)
  await userEvent.click(bell)
  await isDisabled(e, 'checkbox', pushName)
  await isChecked(e, 'checkbox', pushName, false)
}, { parameters: { msw: statefulPrefs() } })
export const SeriesDefaultReading: Story = {
  parameters: { msw: settingsMsw(getJson('/inbox/prefs', { types: {}, toasts: false, seriesDefault: 'Reading' })) },
  play: async ({ canvas }) => { await isChecked(canvas, 'switch', /^Show a popup when a notification arrives/, false) },
}
export const Loading: Story = {
  parameters: { msw: settingsMsw(getHang('/inbox/prefs')) },
  play: async ({ canvas }) => { await noRole(canvas, 'heading', 'Notifications') },
}
export const LoadFailed: Story = {
  parameters: { msw: settingsMsw(getFail('/inbox/prefs')) },
  play: async ({ canvas }) => { await noRole(canvas, 'heading', 'Notifications') },
}
