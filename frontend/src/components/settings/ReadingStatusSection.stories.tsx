import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { expectSavedAtOnce, recordServer } from '../../../.storybook/mocks/record'
import { pastTheClaimWindow, toastsSaying } from '../../../.storybook/mocks/toasts'
import type { ReadingStatusSettings } from '../../api/hooks'
import { ReadingStatusSection } from './ReadingStatusSection'

const bothOff = recordServer<ReadingStatusSettings>('/settings/reading-status', { autoHoldDays: null, autoDropDays: null })
const bothOn = recordServer<ReadingStatusSettings>('/settings/reading-status', { autoHoldDays: 45, autoDropDays: 120 })
const onRecord = { parameters: { msw: settingsMsw(...bothOn.handlers) }, beforeEach: bothOn.reset }

const meta = {
  component: ReadingStatusSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw(...bothOff.handlers) },
  beforeEach: bothOff.reset,
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 760 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof ReadingStatusSection>

export default meta
type Story = StoryObj<typeof meta>

export const BothOff: Story = {
  play: async ({ canvas }) => {
    const hold = await canvas.findByRole('switch', { name: /^Put a series on hold when I stop reading it/ })
    await waitFor(() => expect(hold).toBeEnabled())
    await expect(hold).not.toBeChecked()
    await expect(canvas.queryByRole('textbox')).toBeNull()
  },
}

export const BothOn: Story = {
  ...onRecord,
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('textbox', { name: 'Days until on hold' })).toHaveValue('45')
    await expect(canvas.getByRole('textbox', { name: 'Days until dropped' })).toHaveValue('120')
  },
}

/** A typed day count waits for Save, which sends both rules. */
export const DaysWaitForSave: Story = {
  ...onRecord,
  play: async ({ canvas, userEvent }) => {
    const days = await canvas.findByRole('textbox', { name: 'Days until on hold' })
    await userEvent.clear(days)
    await userEvent.type(days, '60')
    await expect(await canvas.findByText('Days until on hold is not saved')).toBeVisible()
    await expect(bothOn.sent).toHaveLength(0)
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(bothOn.sent).toEqual([{ autoHoldDays: 60, autoDropDays: 120 }]))
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
  },
}

export const RuleSavesAtOnce: Story = {
  ...onRecord,
  play: async ({ canvas, userEvent }) => {
    const hold = await canvas.findByRole('switch', { name: 'Put a series on hold when I stop reading it' })
    await expectSavedAtOnce({ canvas, userEvent }, bothOn, () => userEvent.click(hold), { autoHoldDays: null })
    await expect(await canvas.findByRole('textbox', { name: 'Days until on hold' })).toHaveValue('45')
  },
}

export const SwitchOnHold: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('switch', { name: 'Put a series on hold when I stop reading it' }))
    await waitFor(() => expect(bothOff.sent).toEqual([{ autoHoldDays: 30, autoDropDays: null }]))
  },
}

/** Placeholder rows while the rules load, not two switches that look off. */
export const Loading: Story = {
  parameters: { msw: [http.get(api('/settings/reading-status'), () => neverResolve()), ...settingsMsw()] },
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('[aria-busy]')).not.toBeNull())
    await expect(canvas.queryByRole('switch')).toBeNull()
  },
}

export const LoadFailed: Story = {
  parameters: {
    msw: [http.get(api('/settings/reading-status'), () => failWith(500, 'Settings store is offline')), ...settingsMsw()],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load your reading status rules")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(canvas.queryByRole('switch')).toBeNull()
    // Said once, in place.
    await pastTheClaimWindow()
    await expect(toastsSaying('Settings store is offline')).toHaveLength(0)
  },
}
