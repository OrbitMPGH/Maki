import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { archivedLibrarySeries, libraryHandlers } from '../../../.storybook/mocks/library'
import { ArchivedList } from './ArchivedList'

const meta = {
  component: ArchivedList,
  tags: ['ai-generated'],
  args: {
    series: archivedLibrarySeries,
    selectMode: false,
    selectedIds: new Set<number>(),
    readTracking: true,
    onToggle: fn(),
    canRestore: true,
    canRemoveFiles: true,
    canDelete: true,
    onRate: fn(),
    onAction: fn(),
  },
  parameters: { layout: 'padded', msw: libraryHandlers },
} satisfies Meta<typeof ArchivedList>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByRole('button', { name: /^Restore / })).toHaveLength(archivedLibrarySeries.length))
    await expect(await canvas.findByText('Removed')).toBeVisible()
    // Sizes and skipped counts come with the list; no row asks for its own.
    await expect(canvas.getAllByText(/GB on disk/).length).toBeGreaterThan(0)
    await expect(canvas.getByText(/2 .*skipped/)).toBeVisible()
  },
}

export const RestoreFires: Story = {
  play: async ({ args, canvas, userEvent }) => {
    const buttons = await canvas.findAllByRole('button', { name: /^Restore / })
    await userEvent.click(buttons[0])
    await expect(args.onAction).toHaveBeenCalledWith('restore', archivedLibrarySeries[0])
  },
}

export const ReadOnly: Story = {
  args: { canRestore: false, canRemoveFiles: false, canDelete: false },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(archivedLibrarySeries[0].displayTitle)).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^Restore / })).toBeNull()
  },
}

export const SelectMode: Story = {
  args: { selectMode: true, selectedIds: new Set([archivedLibrarySeries[0].id]) },
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => expect(canvas.getAllByRole('checkbox')).toHaveLength(archivedLibrarySeries.length))
    await expect(canvas.queryByRole('button', { name: /^Restore / })).toBeNull()
    // The hidden actions keep their width, so the date and files columns stay where they were.
    const actions = canvasElement.querySelector<HTMLElement>('.archived-row-actions')!
    await expect(getComputedStyle(actions).visibility).toBe('hidden')
    await expect(actions.getBoundingClientRect().width).toBeGreaterThan(0)
  },
}

/** Deleting files or the series sits in the row's menu, so the row itself shows no red. */
export const DeleteFromMenu: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const [first] = await canvas.findAllByRole('button', { name: /^Actions for / })
    await userEvent.click(first)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Delete series' }))
    await waitFor(() => expect(args.onAction).toHaveBeenCalledWith('delete', archivedLibrarySeries[0]))
  },
}
