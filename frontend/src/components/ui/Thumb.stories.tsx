import type { ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { Thumb } from './Thumb'

const sizeRow = (props: Partial<ComponentProps<typeof Thumb>>) => (
  <div style={{ display: 'flex', gap: 16, alignItems: 'flex-end' }}>
    {(['sm', 'md', 'lg'] as const).map((size) => <Thumb key={size} {...props} size={size} />)}
  </div>
)

const meta = {
  component: Thumb, tags: ['ai-generated'], parameters: { layout: 'padded' },
  args: { src: '/api/v1/mediacover/1/cover.jpg', alt: 'Lanterns Over Kasumi' },
} satisfies Meta<typeof Thumb>

export default meta
type Story = StoryObj<typeof meta>

export const Medium: Story = { args: { size: 'md' }, play: async ({ canvas }) => { await expect(await canvas.findByAltText('Lanterns Over Kasumi')).toBeVisible() } }
export const Sizes: Story = { render: (args) => sizeRow(args) }
export const NoCover: Story = { render: () => sizeRow({}) }
