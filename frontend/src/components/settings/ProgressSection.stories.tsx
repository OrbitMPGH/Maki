import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { expectSavedAtOnce, recordServer } from '../../../.storybook/mocks/record'
import { progressSettings, progressSummary } from '../../../.storybook/mocks/settings/data'
import type { ProgressSettings } from '../../api/hooks'
import { ProgressSection } from './ProgressSection'

const meta = {
  component: ProgressSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 760 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof ProgressSection>

export default meta
type Story = StoryObj<typeof meta>

export const WithGoals: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Every week: 40 chapters/)).toBeVisible()
    await expect(await canvas.findByText(/Every month: 2 series finished/)).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Track progress and achievements/ })).toBeChecked())
  },
}


/** On a phone the period control wraps, so a yearly goal can still be picked. */
export const WithGoalsOnPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, userEvent }) => {
    const yearly = await canvas.findByText('Every year')
    await expect(yearly.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth)
    await userEvent.click(yearly)
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Every year' })).toBeChecked())
  },
}

export const TrackingOff: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/progress/settings'), () => HttpResponse.json({ ...progressSettings, enabled: false }))),
  },
  play: async ({ canvas }) => {
    const streaks = await canvas.findByRole('switch', { name: /^Show reading streaks/ })
    await waitFor(() => expect(streaks).toBeDisabled())
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Set goal' })).toBeDisabled())
  },
}

const progress = recordServer<ProgressSettings>('/progress/settings', { ...progressSettings, timeZone: 'Asia/Tokyo' })

export const SavesAtOnce: Story = {
  parameters: { msw: settingsMsw(...progress.handlers) },
  beforeEach: progress.reset,
  play: async ({ canvas, userEvent }) => {
    const streaks = await canvas.findByRole('switch', { name: 'Show reading streaks' })
    await expectSavedAtOnce({ canvas, userEvent }, progress, () => userEvent.click(streaks), { showStreaks: false })
    await userEvent.click(canvas.getByRole('combobox', { name: 'Time zone' }))
    await userEvent.click(await within(document.body).findByRole('option', { name: 'UTC' }))
    await waitFor(() => expect(progress.stored()).toEqual({ ...progressSettings, timeZone: 'UTC' }))
  },
}

export const NoGoals: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/progress/summary'), () => HttpResponse.json({ ...progressSummary, goals: [] }))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Reading goals')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Remove goal' })).toBeNull()
  },
}

export const RemoveAGoal: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const [first] = await canvas.findAllByRole('button', { name: 'Remove goal' })
    await userEvent.click(first)
    const dialog = await body.findByRole('dialog')
    await waitFor(() => expect(dialog).toBeVisible())
    await expect(await within(dialog).findByText('Your reading history is not affected. You can set a new goal at any time.')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Remove goal' }))
    await waitFor(() => expect(body.queryByRole('dialog')).toBeNull())
  },
}

export const Loading: Story = {
  parameters: { msw: settingsMsw(http.get(api('/progress/settings'), () => neverResolve())) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: /Progress/ })).toBeVisible()
    await expect(canvas.queryByRole('switch')).toBeNull()
  },
}

export const LoadFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/progress/settings'), () => failWith(500))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: /Progress/ })).toBeVisible()
    await expect(await canvas.findByText("Couldn't load your progress settings")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}
