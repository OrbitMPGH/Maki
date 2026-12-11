import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { pastTheClaimWindow, toastsSaying } from '../../../.storybook/mocks/toasts'
import { ReadingStatusSection } from './ReadingStatusSection'

const saved = fn()

const withRules = (autoHoldDays: number | null, autoDropDays: number | null) => [
  http.get(api('/settings/reading-status'), () => HttpResponse.json({ autoHoldDays, autoDropDays })),
  http.put(api('/settings/reading-status'), async ({ request }) => {
    const body = await request.json()
    saved(body)
    return HttpResponse.json(body)
  }),
  ...settingsMsw(),
]

const meta = {
  component: ReadingStatusSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: withRules(null, null) },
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
  parameters: { msw: withRules(45, 120) },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Days without reading before a series is put on hold' })).toHaveValue('45 days'))
    await expect(canvas.getByRole('textbox', { name: 'Days without reading before a series is dropped' })).toHaveValue('120 days')
  },
}

/** Enter saves a typed day count without leaving the field. */
export const EnterSavesDays: Story = {
  parameters: { msw: withRules(45, null) },
  play: async ({ canvas, userEvent }) => {
    const days = await canvas.findByRole('textbox', { name: 'Days without reading before a series is put on hold' })
    await waitFor(() => expect(days).toHaveValue('45 days'))
    saved.mockClear()
    await userEvent.clear(days)
    await userEvent.type(days, '60{Enter}')
    await waitFor(() => expect(saved).toHaveBeenCalledWith({ autoHoldDays: 60, autoDropDays: null }))
    await expect(days).toHaveFocus()
  },
}

export const SwitchOnHold: Story = {
  play: async ({ canvas, userEvent }) => {
    const hold = await canvas.findByRole('switch', { name: /^Put a series on hold when I stop reading it/ })
    await waitFor(() => expect(hold).toBeEnabled())
    await userEvent.click(hold)
    await waitFor(() => expect(saved).toHaveBeenCalledWith({ autoHoldDays: 30, autoDropDays: null }))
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
