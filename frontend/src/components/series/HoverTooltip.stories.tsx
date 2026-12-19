import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { Badge } from '@mantine/core'
import { bodyOf, noText, seeRole } from '../../../.storybook/storyHelpers'
import { HoverTooltip } from './HoverTooltip'

const meta = { component: HoverTooltip, tags: ['ai-generated'], args: { label: 'Downloaded from MangaDex, 24 pages at 1200px', children: <Badge>Ch.12</Badge> } } satisfies Meta<typeof HoverTooltip>
export default meta
type Story = StoryObj<typeof meta>

export const OpensOnHover: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const badge = (await canvas.findByText('Ch.12')).closest<HTMLElement>('.mantine-Badge-root')!
    await expect(badge).toHaveAccessibleDescription(/24 pages at 1200px/)
    await userEvent.hover(badge)
    await expect(await seeRole(bodyOf(canvasElement), 'tooltip')).toHaveTextContent(/24 pages at 1200px/)
  },
}
export const Disabled: Story = {
  args: { disabled: true },
  play: async ({ canvas, canvasElement, userEvent }) => { await userEvent.hover(await canvas.findByText('Ch.12')); await noText(bodyOf(canvasElement), /24 pages/) },
}
