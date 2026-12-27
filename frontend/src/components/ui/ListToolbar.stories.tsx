import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { ActionIcon } from '@mantine/core'
import { IconCircleCheck, IconListCheck, IconStack } from '../../lib/icons'
import { FilterMenuButton, FilterToggleButton, SortControl } from '../ListControls'
import { FilterChip, ListToolbar, type ListToolbarProps } from './ListToolbar'
import { ViewModeToggle } from './viewPrefs'
import { Menu } from './Menu'

const statuses = [
  { value: 'done', label: 'Completed', count: 96 },
  { value: 'failed', label: 'Failed', count: 12 },
]

/** A list with every place filled, holding its own filters as a page does. */
function Everything(props: Partial<ListToolbarProps>) {
  const [query, setQuery] = useState('')
  const [status, setStatus] = useState<string | null>(null)
  const [grouped, setGrouped] = useState(true)
  const shown = statuses.find((s) => s.value === status)?.count ?? 221
  return (
    <ListToolbar
      label="Search and filter"
      search={{ value: query, onChange: setQuery, onClear: () => setQuery(''), placeholder: 'Search series' }}
      filterCount={status ? 1 : 0}
      filters={
        <>
          <FilterMenuButton
            icon={IconCircleCheck}
            label="Status"
            anyLabel="All statuses"
            options={statuses}
            value={status}
            onChange={setStatus}
          />
          <FilterToggleButton icon={IconStack} label="Grouped" pressed={grouped} onChange={setGrouped} />
        </>
      }
      count={`${shown} of 221`}
      shown={shown}
      sort={
        <SortControl
          value="added"
          options={[{ value: 'added', label: 'Recently added' }]}
          onChange={() => {}}
        />
      }
      view={<ViewModeToggle value="grid" onChange={() => {}} />}
      tools={
        <ActionIcon size="input-sm" variant="default" aria-label="Select">
          <IconListCheck size={16} />
        </ActionIcon>
      }
      more={<Menu.Item>Manage tags</Menu.Item>}
      morePhone={<Menu.Item>Reverse sort order</Menu.Item>}
      chips={status && <FilterChip label={statuses.find((s) => s.value === status)!.label} onRemove={() => setStatus(null)} />}
      onClear={() => setStatus(null)}
      {...props}
    />
  )
}

const meta = {
  component: ListToolbar,
  tags: ['ai-generated'],
  args: { label: 'Search and filter' },
  render: () => <Everything />,
} satisfies Meta<typeof ListToolbar>

export default meta
type Story = StoryObj<typeof meta>

/** The end group holds the right edge, and a filter that is set stands below as a chip. */
export const EverythingSet: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Status' }))
    await userEvent.click(await within(canvasElement.ownerDocument.body).findByRole('menuitemradio', { name: /^Failed/ }))
    await expect(await canvas.findByText('12 of 221')).toBeVisible()
    const chip = await canvas.findByRole('button', { name: 'Remove filter: Failed' })
    const row = canvasElement.querySelector('.list-toolbar-row')!.getBoundingClientRect()
    const end = canvasElement.querySelector('.list-toolbar-end')!.getBoundingClientRect()
    await expect(Math.abs(row.right - end.right)).toBeLessThan(1)
    // Taken off with the keyboard, the chip hands its focus on instead of dropping it to the page.
    chip.focus()
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Remove filter: Failed' })).toBeNull())
    await expect(canvas.getByRole('textbox', { name: 'Search series' })).toHaveFocus()
  },
}

export const SearchAndSort: Story = {
  render: () => (
    <Everything
      filters={undefined}
      count={undefined}
      view={undefined}
      tools={undefined}
      more={undefined}
      morePhone={undefined}
    />
  ),
}

/** Waiting for its results, the search shows the bar the catalogue search has. */
export const Pending: Story = {
  render: () => (
    <Everything search={{ value: 'lan', onChange: fn(), onClear: fn(), placeholder: 'Search series', pending: true }} />
  ),
}

/** 360 px: one line, with the filters behind one button and sort and view in the menu. */
export const Phone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await expect(canvas.queryByRole('button', { name: 'Status' })).toBeNull()
    await userEvent.click(await canvas.findByRole('button', { name: 'Filters' }))
    const dialog = await body.findByRole('dialog', { name: 'Filters' })
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Status' }))
    await userEvent.click(await body.findByRole('menuitemradio', { name: /^Failed/ }))
    // It works at once: the list behind counts 12 and so does the button that closes the window.
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Show 12' }))
    await waitFor(() => expect(body.queryByRole('dialog')).toBeNull())
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Filters, 1 active' })).toHaveFocus())
    await expect(canvas.getByRole('button', { name: 'Remove filter: Failed' })).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'More options' }))
    await expect(await body.findByRole('menuitem', { name: 'Reverse sort order' })).toBeVisible()
  },
}

export const RightToLeft: Story = {
  render: () => (
    <div dir="rtl">
      <Everything />
    </div>
  ),
}
