import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { getFail, getHang, getJson, spyJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { pastTheClaimWindow, toastsSaying } from '../../../.storybook/mocks/toasts'
import { calledWith, noRole, seeRole, seeText, withMaxWidth } from '../../../.storybook/storyHelpers'
import { ReadingStatusSection } from './ReadingStatusSection'

const saved = fn()
const withRules = (autoHoldDays: number | null, autoDropDays: number | null) => [
  getJson('/settings/reading-status', { autoHoldDays, autoDropDays }),
  spyJson('put', '/settings/reading-status', (b) => saved(b)),
  ...settingsMsw(),
]
const holdName = 'Days without reading before a series is put on hold'

const meta = {
  component: ReadingStatusSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: withRules(null, null) },
  decorators: [withMaxWidth(760)],
} satisfies Meta<typeof ReadingStatusSection>

export default meta
type Story = StoryObj<typeof meta>

export const BothOff: Story = {
  play: async ({ canvas }) => {
    const hold = await canvas.findByRole('switch', { name: /^Put a series on hold when I stop reading it/ })
    await waitFor(() => expect(hold).toBeEnabled())
    await expect(hold).not.toBeChecked()
    await noRole(canvas, 'textbox')
  },
}
export const BothOn: Story = {
  parameters: { msw: withRules(45, 120) },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('textbox', { name: holdName })).toHaveValue('45 days'))
    await expect(canvas.getByRole('textbox', { name: 'Days without reading before a series is dropped' })).toHaveValue('120 days')
  },
}
export const EnterSavesDays: Story = {
  parameters: { msw: withRules(45, null) },
  play: async ({ canvas, userEvent }) => {
    const days = await canvas.findByRole('textbox', { name: holdName })
    await waitFor(() => expect(days).toHaveValue('45 days'))
    saved.mockClear()
    await userEvent.clear(days)
    await userEvent.type(days, '60{Enter}')
    await calledWith(saved, { autoHoldDays: 60, autoDropDays: null })
    await expect(days).toHaveFocus()
  },
}
export const SwitchOnHold: Story = {
  play: async ({ canvas, userEvent }) => {
    const hold = await canvas.findByRole('switch', { name: /^Put a series on hold when I stop reading it/ })
    await waitFor(() => expect(hold).toBeEnabled())
    await userEvent.click(hold)
    await calledWith(saved, { autoHoldDays: 30, autoDropDays: null })
  },
}
export const Loading: Story = {
  parameters: { msw: [getHang('/settings/reading-status'), ...settingsMsw()] },
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('[aria-busy]')).not.toBeNull())
    await noRole(canvas, 'switch')
  },
}
export const LoadFailed: Story = {
  parameters: { msw: [getFail('/settings/reading-status', 500, 'Settings store is offline'), ...settingsMsw()] },
  play: async ({ canvas }) => {
    await seeText(canvas, "Couldn't load your reading status rules")
    await seeRole(canvas, 'button', 'Retry')
    await noRole(canvas, 'switch')
    await pastTheClaimWindow()
    await expect(toastsSaying('Settings store is offline')).toHaveLength(0)
  },
}
