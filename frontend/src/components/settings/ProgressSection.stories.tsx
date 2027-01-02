import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { expectSavedAtOnce, recordServer } from '../../../.storybook/mocks/record'
import { progressSettings, progressSummary } from '../../../.storybook/mocks/settings/data'
import type { ProgressSettings, ReadingGoal } from '../../api/hooks'
import { onPhone } from '../../../.storybook/phone'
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
    await expect(await canvas.findByRole('button', { name: 'This week: 27 of 40 chapters' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /^This month: 2 of 2 series.*, reached$/ })).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Track progress and achievements/ })).toBeChecked())
    await expect(canvas.getByText(/^Streaks shown\. Your reading day ends at midnight/)).toBeVisible()
  },
}

/** On a phone the period control wraps, so a yearly goal can still be picked. */
export const WithGoalsOnPhone: Story = {
  ...onPhone(),
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Add a goal' }))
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
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Track progress/ })).not.toBeChecked())
    await expect(canvas.getByRole('button', { name: /^Add a goal/ })).toBeDisabled()
    await expect(await canvas.findByRole('button', { name: 'This week: 27 of 40 chapters. Needs progress tracking' })).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: /^Track progress/ }))
    const streaks = await canvas.findByRole('switch', { name: /^Show reading streaks/ })
    await waitFor(() => expect(streaks).toBeDisabled())
  },
}

const progress = recordServer<ProgressSettings>('/progress/settings', { ...progressSettings, timeZone: 'Asia/Tokyo' })

export const SavesAtOnce: Story = {
  parameters: { msw: settingsMsw(...progress.handlers) },
  beforeEach: progress.reset,
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Track progress/ }))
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
    await expect(await canvas.findByRole('button', { name: 'Add a goal' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^This/ })).toBeNull()
  },
}

const goals = (() => {
  let stored: ReadingGoal[] = []
  const sent: unknown[] = []
  return {
    sent,
    reset() {
      stored = progressSummary.goals.map((goal) => ({ ...goal }))
      sent.length = 0
    },
    handlers: [
      http.get(api('/progress/summary'), () => HttpResponse.json({ ...progressSummary, goals: stored })),
      http.put(api('/progress/goals'), async ({ request }) => {
        const body = (await request.json()) as Pick<ReadingGoal, 'period' | 'metric' | 'target'>
        sent.push(body)
        const same = stored.find((goal) => goal.period === body.period && goal.metric === body.metric)
        stored = same
          ? stored.map((goal) => (goal === same ? { ...goal, target: body.target } : goal))
          : [...stored, { ...stored[0], ...body, id: 99, progress: 1 }]
        return HttpResponse.json(stored)
      }),
      http.delete(api('/progress/goals/:id'), ({ params }) => {
        stored = stored.filter((goal) => goal.id !== Number(params.id))
        return new HttpResponse(null, { status: 204 })
      }),
    ],
  }
})()
const onGoals = { parameters: { msw: settingsMsw(...goals.handlers) }, beforeEach: goals.reset }

/** A target typed on the page is there after a look at the rows, and the cell says it is not saved. */
export const AddAGoal: Story = {
  ...onGoals,
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Add a goal' }))
    const target = await canvas.findByRole('textbox', { name: 'Goal target' })
    await userEvent.clear(target)
    await userEvent.type(target, '5')
    await userEvent.click(canvas.getByRole('button', { name: /^Back/ }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Add a goal Not saved' }))
    await expect(await canvas.findByRole('textbox', { name: 'Goal target' })).toHaveValue('5')
    await userEvent.click(canvas.getByRole('button', { name: 'Set goal' }))
    await expect(await canvas.findByRole('button', { name: 'Today: 1 of 5 chapters' })).toBeVisible()
    await expect(goals.sent).toEqual([{ period: 'Day', metric: 'Chapters', target: 5 }])
    await expect(await canvas.findByRole('button', { name: 'Add a goal' })).toBeVisible()
  },
}

/** What is read now stands under the number, for the period and the kind that are picked. */
export const AddAGoalWithYourPace: Story = {
  ...onGoals,
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Add a goal' }))
    await expect(await canvas.findByText(/^You read about \d+ chapters a day$/)).toBeVisible()
    await userEvent.click(canvas.getByText('Every week'))
    await userEvent.click(canvas.getByText('minutes read'))
    await expect(await canvas.findByText(/^You read about [\d,]+ minutes a week$/)).toBeVisible()
    await userEvent.click(canvas.getByText('series finished'))
    await waitFor(() => expect(canvas.queryByText(/^You read about/)).toBeNull())
  },
}

/** Closing the window with a new target typed asks first. */
export const ChangeAGoal: Story = {
  ...onGoals,
  play: async ({ canvas, userEvent }) => {
    const body = within(document.body)
    await userEvent.click(await canvas.findByRole('button', { name: /^This week/ }))
    const target = await body.findByRole('textbox', { name: 'Goal target' })
    await expect(await body.findByText(/^13 to go/)).toBeVisible()
    await userEvent.clear(target)
    await userEvent.type(target, '30')
    await expect(await body.findByText(/^3 to go/)).toBeVisible()
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.getAllByRole('dialog').length + body.queryAllByRole('alertdialog').length).toBeGreaterThan(1))
    await userEvent.click(await body.findByRole('button', { name: 'Keep editing' }))
    await expect(target).toHaveValue('30')
    await userEvent.click(body.getByRole('button', { name: 'Save' }))
    await expect(await canvas.findByRole('button', { name: 'This week: 27 of 30 chapters' })).toBeVisible()
  },
}

export const RemoveAGoal: Story = {
  ...onGoals,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: /^This week/ }))
    await userEvent.click(await body.findByRole('button', { name: 'Remove goal' }))
    const dialog = await body.findByRole('dialog', { name: 'Remove this reading goal?' })
    await waitFor(() => expect(dialog).toBeVisible())
    await expect(await within(dialog).findByText('Your reading history is not affected. You can set a new goal at any time.')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Remove goal' }))
    await waitFor(() => expect(body.queryByRole('dialog')).toBeNull())
    await waitFor(() => expect(canvas.queryByRole('button', { name: /^This week/ })).toBeNull())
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
