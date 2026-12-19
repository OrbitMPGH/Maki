import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { continueReading } from '../../../.storybook/mocks/home'
import { rolePlay, withBox } from '../../../.storybook/storyHelpers'
import { NextUpList } from './NextUpList'

const meta = {
  component: NextUpList, tags: ['ai-generated'], args: { items: continueReading.slice(1) },
  parameters: { layout: 'padded' }, decorators: [withBox({ maxWidth: 340, height: 420 })],
} satisfies Meta<typeof NextUpList>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    const list = within(await canvas.findByRole('region', { name: 'Next up' }))
    await expect(list.getByRole('heading', { level: 2, name: 'Next up' })).toBeVisible()
    await expect(list.getByRole('link', { name: /Ashen Crown Regression/ })).toHaveAttribute('href', expect.stringContaining('/read/'))
  },
}
export const ScrollsInsideTheCard: Story = { args: { items: continueReading }, play: rolePlay('region', 'Next up') }
export const ProgressUsesTheAccent: Story = {
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('region', { name: 'Next up' })
    const fills = [...canvasElement.querySelectorAll<HTMLElement>('.next-up-bar > span')]
    const counts = [...canvasElement.querySelectorAll<HTMLElement>('.next-up-unread')]
    await waitFor(() => expect(fills.length).toBeGreaterThan(1))
    const probe = document.createElement('span')
    probe.style.background = 'var(--brand)'
    canvasElement.appendChild(probe)
    const brand = getComputedStyle(probe).backgroundColor
    probe.remove()
    for (const fill of fills) await expect(getComputedStyle(fill).backgroundColor).toBe(brand)
    await expect(new Set(counts.map((c) => getComputedStyle(c).color)).size).toBe(1)
  },
}
