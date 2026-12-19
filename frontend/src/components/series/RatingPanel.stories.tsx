import { useState, type ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { getJson } from '../../../.storybook/mocks/api'
import { ratingSettings } from '../../../.storybook/mocks/shared'
import { calledTimes, calledWith, clickBtn, noRole, seeRole, seeText, textPlay, type Scope, type TextMatch } from '../../../.storybook/storyHelpers'
import { RatingPanel } from './RatingPanel'

const decimal = { msw: [getJson('/settings/ratings', { ...ratingSettings, precision: 'decimal' })] }
const groupOf = async (canvas: Scope, name: TextMatch) => within(await canvas.findByRole('group', { name }))

const meta = {
  component: RatingPanel,
  tags: ['ai-generated'],
  args: { seriesId: 1, value: 8, finished: true, breakdown: { story: 8, characters: 9, art: 6 }, onChange: fn(), onClear: fn() },
} satisfies Meta<typeof RatingPanel>
export default meta

type Story = StoryObj<typeof meta>
type Props = Partial<ComponentProps<typeof RatingPanel>>

function Closable(args: ComponentProps<typeof RatingPanel>) {
  const [open, setOpen] = useState(true)
  return <><button type="button" onClick={() => setOpen(false)}>Close panel</button>{open && <RatingPanel {...args} />}</>
}

const closable = (args: Props, play: Story['play'], dec = true): Story => ({ args, ...(dec ? { parameters: decimal } : {}), render: Closable, play })
const breakdown = (play: NonNullable<Story['play']>, args?: Props, dec = false): Story => ({
  ...(args ? { args } : {}), ...(dec ? { parameters: decimal } : {}),
  play: async (ctx) => { await clickBtn(ctx.canvas, ctx.userEvent, /Break it down/); await play(ctx) },
})

export const PickAWordSavesOnClose = closable({ value: 7 }, async ({ args, canvas, userEvent }) => {
  const words = await groupOf(canvas, 'Your rating')
  await expect(words.getByRole('button', { name: 'Good', pressed: true })).toBeVisible()
  await clickBtn(words, userEvent, 'Excellent')
  await waitFor(() => expect(words.getByRole('button', { name: 'Excellent' })).toHaveAttribute('aria-pressed', 'true'))
  await expect(args.onChange).not.toHaveBeenCalled()
  await clickBtn(canvas, userEvent, 'Close panel')
  await calledTimes(args.onChange, 1); await calledWith(args.onChange, 9)
}, false)
export const TheCurrentWordKeepsTheDecimal = closable({ value: 7.8 }, async ({ args, canvas, userEvent }) => {
  await userEvent.click((await groupOf(canvas, 'Your rating')).getByRole('button', { name: 'Very good', pressed: true }))
  await clickBtn(canvas, userEvent, 'Close panel')
  await expect(args.onChange).not.toHaveBeenCalled()
})
export const NudgeSavesOnClose = closable({ value: 7.8 }, async ({ args, canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Raise by 0.1')
  await clickBtn(canvas, userEvent, 'Raise by 0.1')
  await expect(await canvas.findByRole('button', { name: 'Type a rating' })).toHaveTextContent('8.0')
  await expect(args.onChange).not.toHaveBeenCalled()
  await clickBtn(canvas, userEvent, 'Close panel')
  await calledTimes(args.onChange, 1); await calledWith(args.onChange, 8)
})
export const BreakdownOpensTheNextUnscored = breakdown(async ({ args, canvas, userEvent }) => {
  await clickBtn(await groupOf(canvas, 'Enjoyment'), userEvent, 'Good')
  await waitFor(() => expect(canvas.queryByRole('group', { name: 'Enjoyment' })).toBeNull())
  await seeText(canvas, 'Very good 7.5')
  await clickBtn(canvas, userEvent, 'Use')
  await calledWith(args.onChange, 7.5)
}, { value: 7.8 }, true)
export const ScoreEveryCategoryInARow = breakdown(async ({ canvas, userEvent }) => {
  for (const [cat, word] of [['Story', 'Very good'], ['Characters', 'Excellent'], ['Art', 'Decent'], ['Enjoyment', 'Good']]) {
    await clickBtn(await groupOf(canvas, cat), userEvent, word)
  }
  await seeText(canvas, 'Very good 7.5')
}, { value: null, breakdown: null })
export const WholeNumbersUseRoundsTheSuggestion = breakdown(async ({ args, canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Use'); await calledWith(args.onChange, 8)
}, { value: 7 })
export const Matches = breakdown(async ({ canvas }) => { await seeText(canvas, 'Matches your rating') }, { value: 7.8 })
export const ClearRating: Story = {
  play: async ({ args, canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Clear rating'); await calledTimes(args.onClear, 1); await seeText(canvas, 'Not rated') },
}
export const EditCategoriesInThePanel = breakdown(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, /Edit categories/); await seeRole(canvas, 'textbox', 'New category')
}, { canEditCategories: true })
export const SoFar: Story = { args: { value: 7, soFar: true, finished: false, breakdown: { story: 7, characters: 8 } }, play: textPlay('/10 so far') }
export const WithoutBreakdown: Story = {
  args: { breakdown: undefined },
  play: async ({ canvas }) => { await seeRole(canvas, 'group', 'Your rating'); await noRole(canvas, 'button', /Break it down/) },
}
