import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { achievements } from '../../../.storybook/mocks/insights'
import { BadgesPanel } from './BadgesPanel'

const meta = {
  component: BadgesPanel,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  args: { achievements },
} satisfies Meta<typeof BadgesPanel>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('9 of 12 earned')).toBeVisible()
    await expect(canvas.getByText('Not yet')).toBeVisible()
    await expect(canvas.getByRole('heading', { name: 'The library' })).toBeVisible()
    // The three nearest to their next tier, then what somebody has, newest first.
    const names = (list: string) => [...canvasElement.querySelectorAll(`${list} .badge-name`)].map((n) => n.textContent)
    await expect(names('.badge-near')).toHaveLength(3)
    await expect(names('.badge-grid').slice(0, 3)).toEqual(['Ghost Reader', 'Regular', 'On a Roll'])
  },
}

export const OpenABadge: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const card = (await canvas.findAllByRole('button', { name: /^Page Turner/ })).at(-1)!
    await userEvent.click(card)
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Page Turner' })
    await waitFor(() => expect(within(dialog).getByText('Platinum')).toBeVisible())
    await expect(within(dialog).getAllByRole('listitem')).toHaveLength(4)
    await expect(within(dialog).getByText('1,000 chapters')).toBeVisible()
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(card).toHaveFocus())
  },
}

/** Counted in one go: the day says nothing, so it stays out and the month is on the hover. */
export const AllOnOneDay: Story = {
  args: {
    achievements: achievements.map((a) => ({ ...a, unlockedAt: a.unlockedAt && '2026-08-07T12:00:00Z' })),
  },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('9 of 12 earned')).toBeVisible()
    await expect(canvasElement.querySelector('.badge-day')).toBeNull()
  },
}

/** A new reader: everything still to get. */
export const NothingEarned: Story = {
  args: {
    achievements: achievements.map((a) => ({
      ...a,
      tier: 0,
      tierName: null,
      value: 0,
      nextThreshold: a.tiers[0],
      unlockedAt: null,
      reachedAt: a.tiers.map(() => null),
    })),
  },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('0 of 12 earned')).toBeVisible()
    await expect(canvasElement.querySelector('.badge-near')).toBeNull()
  },
}
