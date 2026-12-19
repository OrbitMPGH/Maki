import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { phoneViewport } from '../../../.storybook/storyHelpers'
import { TableSkeleton } from './TableSkeleton'

const meta = { component: TableSkeleton, tags: ['ai-generated'], args: { columns: 5 }, parameters: { layout: 'padded' } } satisfies Meta<typeof TableSkeleton>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {}
export const FewRows: Story = { args: { columns: 3, rows: 3 } }
export const WideTable: Story = { args: { columns: 8, rows: 10 } }
export const Phone: Story = {
  ...phoneViewport,
  play: async ({ canvasElement }) => {
    await expect([...canvasElement.querySelectorAll('th')].filter((th) => getComputedStyle(th).display !== 'none')).toHaveLength(2)
    const table = canvasElement.querySelector('table')!
    await expect(table.scrollWidth).toBeLessThanOrEqual(table.parentElement!.clientWidth)
  },
}
