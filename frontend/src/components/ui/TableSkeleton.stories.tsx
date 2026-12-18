import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { TableSkeleton } from './TableSkeleton'

const meta = {
  component: TableSkeleton,
  tags: ['ai-generated'],
  args: { columns: 5 },
  parameters: { layout: 'padded' },
} satisfies Meta<typeof TableSkeleton>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {}

export const FewRows: Story = {
  args: { columns: 3, rows: 3 },
}

export const WideTable: Story = {
  args: { columns: 8, rows: 10 },
}

/** A phone stacks table rows into lines, so the outline keeps two columns rather than clipping five. */
export const Phone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvasElement }) => {
    const shown = [...canvasElement.querySelectorAll('th')].filter((th) => getComputedStyle(th).display !== 'none')
    await expect(shown).toHaveLength(2)
    const table = canvasElement.querySelector('table')
    await expect(table!.scrollWidth).toBeLessThanOrEqual(table!.parentElement!.clientWidth)
  },
}
