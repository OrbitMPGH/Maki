import type { Meta, StoryObj } from '@storybook/react-vite'
import { DirectionProvider } from '@mantine/core'
import { http, HttpResponse } from 'msw'
import { expect, waitFor } from 'storybook/test'
import { api, failWith } from '../../../../.storybook/mocks/api'
import { recordServer } from '../../../../.storybook/mocks/record'
import { settingsMsw } from '../../../../.storybook/mocks/settings'
import { opdsOff, progressSummary, readerSettings } from '../../../../.storybook/mocks/settings/data'
import { onPhone } from '../../../../.storybook/phone'
import type { ReadingStatusSettings } from '../../../api/hooks'
import { SettingsShownContext } from '../../../components/settings/settingsPlace'
import { announceSettingsTarget, forgetSettingsTarget, settingAnchor } from '../../../components/settings/settingsTarget'
import { NewSettingsContext } from '../newSettings'
import { SETTINGS_ENTRIES } from '../registry'
import { Layout } from './ReadingTabLayout'

const meta = {
  title: 'pages/settings/ReadingTab',
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div className="settings-content" style={{ display: 'grid', gridTemplateColumns: 'minmax(0, 1fr)', gap: 32, maxWidth: 860 }}>
        <Story />
      </div>
    ),
  ],
  render: () => <Layout />,
} satisfies Meta

export default meta
type Story = StoryObj<typeof meta>

export const Usual: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'This week: 27 of 40 chapters' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'When I stop reading a series Leave it as it is' })).toBeVisible()
    const kavita = await canvas.findByRole('button', { name: /^Kavita read status/ })
    await waitFor(() => expect(kavita).toHaveAccessibleName('Kavita read status Marks go both ways'))
    await expect(await canvas.findByRole('button', { name: 'Reading apps (OPDS) On' })).toBeVisible()
    await expect(canvas.getAllByRole('heading').map((heading) => heading.textContent)).toEqual([
      'Reader profiles', 'Goals and progress', 'Rating and status', 'Reading elsewhere',
    ])
  },
}

/** A new account: no goal, no app, nothing on this device, and no Kavita to talk about. */
export const NothingSetUp: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/progress/summary'), () => HttpResponse.json({ ...progressSummary, goals: [] })),
      http.get(api('/settings/opds'), () => HttpResponse.json(opdsOff)),
      http.get(api('/reader/used'), () => HttpResponse.json({ used: false, kavita: false })),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('button', { name: 'Reading apps (OPDS) Off' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^Kavita read status/ })).toBeNull()
    await userEvent.click(await canvas.findByRole('button', { name: 'KOReader sync Needs the OPDS catalogue' }))
    await expect(await canvas.findByRole('link', { name: 'Open Reading apps (OPDS)' })).toBeVisible()
  },
}

const rules = recordServer<ReadingStatusSettings>('/settings/reading-status', { autoHoldDays: 45, autoDropDays: 120 })

/** Typed, back to the rows, and in again: the days are still there, and only Save sends them. */
export const DaysTypedAndBack: Story = {
  parameters: { msw: settingsMsw(...rules.handlers) },
  beforeEach: rules.reset,
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(
      await canvas.findByRole('button', { name: 'When I stop reading a series On hold after 45 days, dropped after 120 days' }),
    )
    const days = await canvas.findByRole('textbox', { name: 'Days until on hold' })
    await userEvent.clear(days)
    await userEvent.type(days, '60')
    await userEvent.click(canvas.getByRole('button', { name: /^Back/ }))
    await userEvent.click(await canvas.findByRole('button', { name: /^When I stop reading a series.*Not saved/ }))
    await expect(await canvas.findByRole('textbox', { name: 'Days until on hold' })).toHaveValue('60')
    await expect(rules.sent).toHaveLength(0)
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(rules.sent).toEqual([{ autoHoldDays: 60, autoDropDays: 120 }]))
  },
}

/** What couldn't be read says so on its own row, and the rest of the tab stands. */
export const SomeFailed: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/progress/summary'), () => failWith(500)),
      http.get(api('/settings/opds'), () => failWith(500)),
      http.get(api('/settings/reader'), () => HttpResponse.json({ ...readerSettings, kavitaLive: 'Unreachable' })),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: "Reading apps (OPDS) Couldn't load" })).toBeVisible()
    await expect(await canvas.findByText("Couldn't load your goals")).toBeVisible()
    await expect(await canvas.findByRole('button', { name: "Kavita read status Can't reach Kavita" })).toBeVisible()
  },
}

export const NewOnRows: Story = {
  render: () => (
    <NewSettingsContext value={new Set(['adaptive-scrolling', 'keyboard-shortcuts', 'ratings', 'reading-status'])}>
      <Layout />
    </NewSettingsContext>
  ),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Scores New/ })).toBeVisible()
  },
}

/** An account that may not use reading apps. */
export const MemberWithoutApps: Story = {
  parameters: { auth: 'reader' },
  render: () => (
    <SettingsShownContext
      value={new Set(['reader', 'keyboard-shortcuts', 'progress', 'rating-prompts', 'ratings', 'reading-status', 'offline-reading', 'kavita-sync'])}
    >
      <Layout />
    </SettingsShownContext>
  ),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Offline on this device/ })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^Reading apps/ })).toBeNull()
    await expect(canvas.queryByRole('button', { name: /^KOReader sync/ })).toBeNull()
  },
}

/** The palette, the New tab and a guide's link name any of these: each lands on something in sight. */
export const EveryLinkLands: Story = {
  play: async (context) => {
    await Usual.play!(context)
    for (const { id, within: card } of SETTINGS_ENTRIES.filter((entry) => entry.tab === 'reading')) {
      announceSettingsTarget(id)
      await waitFor(() => {
        const anchor = settingAnchor(id, card)
        expect(anchor, id).not.toBeNull()
        expect(anchor!.closest('[hidden], [inert]'), id).toBeNull()
        expect(anchor!.getClientRects().length, id).toBeGreaterThan(0)
      })
    }
    forgetSettingsTarget()
  },
}

export const Phone: Story = {
  ...onPhone(),
  play: async (context) => {
    await Usual.play!(context)
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth)
  },
}

export const RightToLeft: Story = {
  render: () => (
    <DirectionProvider initialDirection="rtl" detectDirection={false}>
      <div dir="rtl" style={{ display: 'grid', gridTemplateColumns: 'minmax(0, 1fr)', gap: 32 }}>
        <Layout />
      </div>
    </DirectionProvider>
  ),
  play: Usual.play,
}
