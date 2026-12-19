import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { getFail, getHang, getJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { progressSettings, progressSummary } from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, clickBtn, dialogOf, isChecked, isDisabled, noRole, phoneViewport, seeRole, seeText, withMaxWidth,
} from '../../../.storybook/storyHelpers'
import { ProgressSection } from './ProgressSection'

const meta = {
  component: ProgressSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(760)],
} satisfies Meta<typeof ProgressSection>

export default meta
type Story = StoryObj<typeof meta>

const story = (play: Story['play'], ...h: HttpHandler[]): Story => ({ ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}), play })

export const WithGoals = story(async ({ canvas }) => {
  await seeText(canvas, /Every week: 40 chapters/, /Every month: 2 series finished/)
  await isChecked(canvas, 'switch', /^Track progress and achievements/)
})
export const WithGoalsOnPhone: Story = {
  ...phoneViewport,
  play: async ({ canvas, userEvent }) => {
    const yearly = await canvas.findByText('Every year')
    await expect(yearly.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth)
    await userEvent.click(yearly)
    await isChecked(canvas, 'radio', 'Every year')
  },
}
export const TrackingOff = story(async ({ canvas }) => {
  await canvas.findByRole('switch', { name: /^Show reading streaks/ })
  await isDisabled(canvas, 'switch', /^Show reading streaks/)
  await isDisabled(canvas, 'button', 'Set goal')
}, getJson('/progress/settings', { ...progressSettings, enabled: false }))
export const NoGoals = story(async ({ canvas }) => {
  await seeText(canvas, 'Reading goals')
  await noRole(canvas, 'button', 'Remove goal')
}, getJson('/progress/summary', { ...progressSummary, goals: [] }))
export const RemoveAGoal = story(async ({ canvas, canvasElement, userEvent }) => {
  await userEvent.click((await canvas.findAllByRole('button', { name: 'Remove goal' }))[0])
  const d = await dialogOf(undefined, canvasElement)
  await seeText(d, 'Your reading history is not affected. You can set a new goal at any time.')
  await clickBtn(d, userEvent, 'Remove goal')
  await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog')).toBeNull())
})
export const Loading = story(async ({ canvas }) => {
  await seeRole(canvas, 'heading', /Progress/)
  await noRole(canvas, 'switch')
}, getHang('/progress/settings'))
export const LoadFailed = story(async ({ canvas }) => {
  await seeRole(canvas, 'heading', /Progress/)
  await seeText(canvas, "Couldn't load your progress settings")
  await seeRole(canvas, 'button', 'Retry')
}, getFail('/progress/settings'))
