import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { ChapterViewMenu } from './ChapterViewMenu'

const meta = {
  title: 'Series/ChapterViewMenu',
  component: ChapterViewMenu,
  tags: ['ai-generated'],
  args: {
    order: { key: 'number', onKey: fn(), descending: false, onDescending: fn() },
    grouping: { checked: true, blockedBy: null, onChange: fn(), active: true, onCollapseAll: fn(), onExpandAll: fn() },
    hidden: new Set(),
    onToggleColumn: fn(),
    foldFinished: { checked: false, onChange: fn() },
    hideUnwanted: { checked: false, onChange: fn() },
  },
} satisfies Meta<typeof ChapterViewMenu>

export default meta
type Story = StoryObj<typeof meta>

const page = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)

/** Every row says its value, opens its choices, and Escape goes back one step. */
export const Panel: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await userEvent.click(canvas.getByRole('button', { name: 'View' }))
    const panel = page(canvasElement)
    await expect(await panel.findByRole('button', { name: /^Order.*Chapter number/ })).toBeVisible()
    await expect(panel.queryByRole('button', { name: /^Show as/ })).toBeNull()
    await userEvent.click(panel.getByRole('button', { name: /^Order/ }))
    await userEvent.click(await panel.findByRole('radio', { name: 'Newest first' }))
    await expect(args.order.onDescending).toHaveBeenCalledWith(true)
    await userEvent.keyboard('{Escape}')
    await userEvent.click(await panel.findByRole('switch', { name: /^Fold finished volumes/ }))
    await expect(args.foldFinished!.onChange).toHaveBeenCalledWith(true)
  },
}

export const SortedByRelease: Story = {
  args: {
    order: { key: 'released', onKey: fn(), descending: true, onDescending: fn() },
    grouping: { checked: true, blockedBy: 'release', onChange: fn(), active: false, onCollapseAll: fn(), onExpandAll: fn() },
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(canvas.getByRole('button', { name: 'View' }))
    await expect(await page(canvasElement).findByRole('button', { name: /^Group by volume/ })).toBeDisabled()
    await expect(page(canvasElement).getByText(/grouping is off while sorting by release date/)).toBeVisible()
  },
}

/** A series with volumes. On the shelf, what only the list has is gone. */
export const WithShelf: Story = {
  render: function Render(args) {
    const [value, onChange] = useState<'list' | 'shelf'>('list')
    return <ChapterViewMenu {...args} showAs={{ value, onChange }} />
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(canvas.getByRole('button', { name: 'View' }))
    const panel = page(canvasElement)
    await userEvent.click(await panel.findByRole('button', { name: /^Show as/ }))
    await userEvent.click(await panel.findByRole('radio', { name: 'Shelf' }))
    await waitFor(() => expect(panel.getByRole('button', { name: /^Show as.*Shelf/ })).toBeVisible())
    await expect(panel.getByRole('button', { name: /^Order.*Oldest first/ })).toBeVisible()
    await expect(panel.queryByRole('button', { name: /^Columns/ })).toBeNull()
    await expect(panel.queryByRole('switch', { name: /^Fold finished volumes/ })).toBeNull()
  },
}
