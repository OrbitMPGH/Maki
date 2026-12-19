import type { Meta, StoryObj } from '@storybook/react-vite'
import { Anchor } from '@mantine/core'
import { Link } from 'react-router-dom'
import { expect } from 'storybook/test'
import { seeText } from '../../../.storybook/storyHelpers'
import { IconBook, IconCompass } from '../../lib/icons'
import { SectionHeader } from './SectionHeader'

const meta = { component: SectionHeader, tags: ['ai-generated'], args: { icon: IconBook, title: 'Continue reading' } } satisfies Meta<typeof SectionHeader>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {}
export const WithCount: Story = {
  args: { icon: IconCompass, title: 'Recommended', count: 24 },
  play: async ({ canvas }) => { await expect(await canvas.findByRole('heading', { level: 2, name: 'Recommended' })).toBeVisible(); await seeText(canvas, '24') },
}
export const WithAction: Story = {
  args: { icon: IconCompass, title: 'Recommended', chevron: true, action: <Anchor component={Link} to="/discover/recommended" size="sm">Show more</Anchor> },
}
