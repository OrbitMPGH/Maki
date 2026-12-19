import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { Group, Menu } from '@mantine/core'
import { expect, fn, waitFor } from 'storybook/test'
import { bodyOf, calledWith, clickBtn, clickRole, clickText, isChecked, noRole, seeText, type ClickUser, type Scope } from '../../../.storybook/storyHelpers'
import {
  DensityControl, DensityMenuItems, ToolbarMenuButton, ViewModeToggle, ViewPrefsControls,
  useViewPrefs, type Density, type TableViewMode,
} from './viewPrefs'

const pickView = async (c: Scope, u: ClickUser, spy: unknown, name: string, val: string) => {
  await clickRole(c, u, 'radio', name); await calledWith(spy, val); await isChecked(c, 'radio', name)
}

const meta = {
  component: ViewModeToggle, tags: ['ai-generated'], args: { value: 'grid', onChange: fn() },
  render: function Render(args) {
    const [value, setValue] = useState<TableViewMode>(args.value)
    return <ViewModeToggle {...args} value={value} onChange={(mode) => { setValue(mode); args.onChange(mode) }} />
  },
} satisfies Meta<typeof ViewModeToggle>

export default meta
type Story = StoryObj<typeof meta>

export const GridToList: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await isChecked(canvas, 'radio', 'Grid view')
    await pickView(canvas, userEvent, args.onChange, 'List view', 'list')
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Grid view' }).getBoundingClientRect().height).toBe(30))
  },
}
export const WithTable: Story = {
  args: { withTable: true },
  play: async ({ args, canvas, userEvent }) => pickView(canvas, userEvent, args.onChange, 'Table view', 'table'),
}
export const ListSelected: Story = { args: { value: 'list' } }
export const DensitySegments: Story = {
  render: function Render() { const [value, setValue] = useState<Density>('default'); return <DensityControl value={value} onChange={setValue} /> },
  play: async ({ canvas, userEvent }) => { await clickText(canvas, userEvent, 'Comfortable'); await isChecked(canvas, 'radio', 'Comfortable') },
}
export const OverflowMenu: Story = {
  render: function Render() {
    const [density, setDensity] = useState<Density>('compact')
    return <Menu withinPortal><Menu.Target><ToolbarMenuButton /></Menu.Target><Menu.Dropdown><DensityMenuItems value={density} onChange={setDensity} /></Menu.Dropdown></Menu>
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const menu = bodyOf(canvasElement)
    await clickBtn(canvas, userEvent, 'More options')
    await waitFor(() => expect(menu.getByRole('menuitem', { name: 'Compact' })).toHaveAttribute('aria-current', 'true'))
    await clickRole(menu, userEvent, 'menuitem', 'Comfortable')
    await clickBtn(canvas, userEvent, 'More options')
    await waitFor(() => expect(menu.getByRole('menuitem', { name: 'Comfortable' })).toHaveAttribute('aria-current', 'true'))
  },
}
export const WithStoredPrefs: Story = {
  beforeEach: () => { try { localStorage.removeItem('story-view'); localStorage.removeItem('story-density') } catch { /* blocked */ } },
  render: function Render() {
    const prefs = useViewPrefs('story')
    return <Group><ViewPrefsControls prefs={prefs} /><span>{prefs.viewMode} / {prefs.density}</span></Group>
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickRole(canvas, userEvent, 'radio', 'List view')
    await seeText(canvas, /^list \//); await noRole(canvas, 'button', 'More options')
    await clickBtn(canvas, userEvent, 'Density')
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitem', 'Compact')
    await seeText(canvas, /\/ compact$/)
  },
}
