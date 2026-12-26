import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { Group } from '@mantine/core'
import {
  DensityControl,
  DensityMenuItems,
  ToolbarMenuButton,
  ViewModeToggle,
  ViewPrefsControls,
  useViewPrefs,
  type Density,
  type TableViewMode,
} from './viewPrefs'
import { Menu } from './Menu'

const meta = {
  component: ViewModeToggle,
  tags: ['ai-generated'],
  args: { value: 'grid', onChange: fn() },
  render: function Render(args) {
    const [value, setValue] = useState<TableViewMode>(args.value)
    return (
      <ViewModeToggle
        {...args}
        value={value}
        onChange={(mode) => {
          setValue(mode)
          args.onChange(mode)
        }}
      />
    )
  },
} satisfies Meta<typeof ViewModeToggle>

export default meta
type Story = StoryObj<typeof meta>

export const GridToList: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Grid view' })).toBeChecked())
    await userEvent.click(await canvas.findByRole('radio', { name: 'List view' }))
    await waitFor(() => expect(args.onChange).toHaveBeenCalledWith('list'))
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'List view' })).toBeChecked())
    // As tall as a small input (36px) less the toggle's padding and border, not collapsed to the icon.
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Grid view' }).getBoundingClientRect().height).toBe(30))
  },
}

export const WithTable: Story = {
  args: { withTable: true },
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('radio', { name: 'Table view' }))
    await waitFor(() => expect(args.onChange).toHaveBeenCalledWith('table'))
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Table view' })).toBeChecked())
  },
}

export const ListSelected: Story = {
  args: { value: 'list' },
}

export const DensitySegments: Story = {
  render: function Render() {
    const [value, setValue] = useState<Density>('default')
    return <DensityControl value={value} onChange={setValue} />
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByText('Comfortable'))
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Comfortable' })).toBeChecked())
  },
}

export const OverflowMenu: Story = {
  render: function Render() {
    const [density, setDensity] = useState<Density>('compact')
    return (
      <Menu withinPortal>
        <Menu.Target>
          <ToolbarMenuButton />
        </Menu.Target>
        <Menu.Dropdown>
          <DensityMenuItems value={density} onChange={setDensity} />
        </Menu.Dropdown>
      </Menu>
    )
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More options' }))
    const menu = within(canvasElement.ownerDocument.body)
    await waitFor(() => expect(menu.getByRole('menuitem', { name: 'Compact' })).toHaveAttribute('aria-current', 'true'))
    await userEvent.click(await menu.findByRole('menuitem', { name: 'Comfortable' }))
    await userEvent.click(await canvas.findByRole('button', { name: 'More options' }))
    await waitFor(() => expect(menu.getByRole('menuitem', { name: 'Comfortable' })).toHaveAttribute('aria-current', 'true'))
  },
}

export const WithStoredPrefs: Story = {
  beforeEach: () => {
    try {
      localStorage.removeItem('story-view')
      localStorage.removeItem('story-density')
    } catch {
      // Storage blocked: the controls start from their defaults anyway.
    }
  },
  render: function Render() {
    const prefs = useViewPrefs('story')
    return (
      <Group>
        <ViewPrefsControls prefs={prefs} />
        <span>
          {prefs.viewMode} / {prefs.density}
        </span>
      </Group>
    )
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('radio', { name: 'List view' }))
    await expect(await canvas.findByText(/^list \//)).toBeVisible()
    // Density sits behind its own named button, never a second "More options".
    await expect(canvas.queryByRole('button', { name: 'More options' })).toBeNull()
    await userEvent.click(await canvas.findByRole('button', { name: 'Density' }))
    await userEvent.click(await within(canvasElement.ownerDocument.body).findByRole('menuitem', { name: 'Compact' }))
    await expect(await canvas.findByText(/\/ compact$/)).toBeVisible()
  },
}
