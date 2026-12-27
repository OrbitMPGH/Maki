import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { Button, Stack, TextInput } from '@mantine/core'
import { expect, fn, waitFor, within } from 'storybook/test'
import { onPhone, swipeDown } from '../../../.storybook/phone'
import { IconArrowRight, IconEyeOff, IconPencil, IconTrash } from '../../lib/icons'
import { DrillPanes } from './DrillPanes'
import { Menu, type MenuProps } from './Menu'
import { Modal } from './Modal'
import { ModalHeading } from './ModalShell'
import { OverflowButton } from './OverflowButton'

function Demo({ onPick, rows = 0, ...props }: Partial<MenuProps> & { onPick: (name: string) => void; rows?: number }) {
  return (
    <Menu position="bottom-end" withinPortal {...props}>
      <Menu.Target>
        <OverflowButton aria-label="Actions for Lanterns Over Kasumi" />
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Label>This series</Menu.Label>
        <Menu.Item leftSection={<IconArrowRight size={16} />} onClick={() => onPick('open')}>
          Open series
        </Menu.Item>
        <Menu.Item leftSection={<IconEyeOff size={16} />} onClick={() => onPick('hide')}>
          Stop monitoring
        </Menu.Item>
        {Array.from({ length: rows }, (_, i) => (
          <Menu.Item key={i} onClick={() => onPick(`week ${i + 1}`)}>
            Week {i + 1}
          </Menu.Item>
        ))}
        <Menu.Divider />
        <Menu.Item color="var(--danger)" leftSection={<IconTrash size={16} />} onClick={() => onPick('delete')}>
          Delete series
        </Menu.Item>
      </Menu.Dropdown>
    </Menu>
  )
}

const meta = {
  component: Demo,
  tags: ['ai-generated'],
  args: { onPick: fn(), sheetTitle: 'Lanterns Over Kasumi' },
  ...onPhone(),
} satisfies Meta<typeof Demo>

export default meta
type Story = StoryObj<typeof meta>

const bodyOf = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)
const standing = async (canvasElement: HTMLElement) => {
  const menu = await bodyOf(canvasElement).findByRole('menu')
  await waitFor(() => expect(Math.round(menu.getBoundingClientRect().bottom)).toBe(window.innerHeight))
  return menu
}

/** Labels, a danger item last, and the title of what it is about. */
export const WithLabels: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    await userEvent.click(within(canvasElement).getByRole('button'))
    const menu = await standing(canvasElement)
    await expect(menu.getBoundingClientRect().width).toBe(390)
    await expect(within(menu).getByText('Lanterns Over Kasumi')).toBeVisible()
    for (const item of within(menu).getAllByRole('menuitem')) {
      await expect(item.getBoundingClientRect().height).toBeGreaterThanOrEqual(48)
    }
    await userEvent.click(within(menu).getByRole('menuitem', { name: 'Stop monitoring' }))
    await expect(args.onPick).toHaveBeenCalledOnce()
    await expect(args.onPick).toHaveBeenCalledWith('hide')
    await waitFor(() => expect(bodyOf(canvasElement).queryByRole('menu')).toBeNull())
  },
}

export const Long: Story = {
  args: { rows: 40, sheetTitle: undefined },
  play: async ({ canvasElement, userEvent }) => {
    await userEvent.click(within(canvasElement).getByRole('button'))
    const menu = await standing(canvasElement)
    await expect(Math.round(menu.getBoundingClientRect().height)).toBe(Math.round(window.innerHeight * 0.8))
    // Without a title of its own it takes the button's name.
    await expect(within(menu).getByText('Actions for Lanterns Over Kasumi')).toBeVisible()
    menu.scrollTop = 300
    swipeDown(within(menu).getByRole('menuitem', { name: 'Week 10' }), 500)
    await expect(menu).toBeVisible()
    swipeDown(menu.querySelector('.sheet-grip')!, 500)
    await waitFor(() => expect(bodyOf(canvasElement).queryByRole('menu')).toBeNull())
  },
}

/** A wide window keeps the menu at its button. */
export const Wide: Story = {
  globals: { viewport: { value: undefined } },
  play: async ({ canvasElement, userEvent }) => {
    await userEvent.click(within(canvasElement).getByRole('button'))
    const menu = await bodyOf(canvasElement).findByRole('menu')
    await expect(menu.querySelector('.sheet-grip')).toBeNull()
    await expect(menu.getBoundingClientRect().width).toBeLessThan(400)
  },
}

function InWindow({ onPick }: { onPick: (name: string) => void }) {
  const [opened, setOpened] = useState(true)
  const [renaming, setRenaming] = useState(false)
  return (
    <Modal opened={opened} onClose={() => setOpened(false)} title={<ModalHeading title="Manage sources" />}>
      <Stack align="flex-start">
        <Demo
          onPick={(name) => {
            onPick(name)
            if (name === 'open') setRenaming(true)
          }}
        />
        <Button leftSection={<IconPencil size={16} />}>Rename</Button>
      </Stack>
      <Modal opened={renaming} onClose={() => setRenaming(false)} title={<ModalHeading title="Rename source" />}>
        <TextInput label="Name" />
      </Modal>
    </Modal>
  )
}

/** An item that opens a window: the menu goes first, and the focus ends in the window. */
export const InAWindow: Story = {
  render: (args) => <InWindow onPick={args.onPick} />,
  play: async ({ canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement)
    await userEvent.click(await body.findByRole('button', { name: 'Actions for Lanterns Over Kasumi' }))
    await userEvent.click(within(await standing(canvasElement)).getByRole('menuitem', { name: 'Open series' }))
    const rename = await body.findByRole('dialog', { name: 'Rename source' })
    await expect(body.queryByRole('menu')).toBeNull()
    await waitFor(() => expect(rename.contains(document.activeElement)).toBe(true))
  },
}

/** Escape and Back take the menu and leave what it was opened from. */
export const ClosesAlone: Story = {
  render: (args) => <InWindow onPick={args.onPick} />,
  play: async ({ args, canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement)
    await userEvent.click(await body.findByRole('button', { name: 'Actions for Lanterns Over Kasumi' }))
    await standing(canvasElement)
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('menu')).toBeNull())
    await expect(body.getByRole('dialog', { name: 'Manage sources' })).toBeVisible()

    await userEvent.click(await body.findByRole('button', { name: 'Actions for Lanterns Over Kasumi' }))
    await standing(canvasElement)
    window.history.back()
    await waitFor(() => expect(body.queryByRole('menu')).toBeNull())
    await expect(body.getByRole('dialog', { name: 'Manage sources' })).toBeVisible()
    await expect(args.onPick).not.toHaveBeenCalled()
    window.history.back()
    await waitFor(() => expect(body.queryByRole('dialog')).toBeNull())
  },
}

function Pages({ onPick }: { onPick: (name: string) => void }) {
  const [page, setPage] = useState('root')
  return (
    <Menu sheetTitle="Lanterns Over Kasumi" classNames={{ dropdown: 'series-actions' }} onOpen={() => setPage('root')}>
      <Menu.Target>
        <OverflowButton />
      </Menu.Target>
      <Menu.Dropdown>
        <DrillPanes page={page} depth={page === 'root' ? 0 : 1} bleed={6}>
          {page === 'root' ? (
            <>
              <Menu.Item closeMenuOnClick={false} onClick={() => setPage('monitor')}>
                Monitor
              </Menu.Item>
              <Menu.Item onClick={() => onPick('rename')}>Rename files</Menu.Item>
              <Menu.Item onClick={() => onPick('move')}>Move series</Menu.Item>
            </>
          ) : (
            <>
              <Menu.Item closeMenuOnClick={false} onClick={() => setPage('root')}>
                Back
              </Menu.Item>
              <Menu.Item onClick={() => onPick('all')}>All chapters</Menu.Item>
            </>
          )}
        </DrillPanes>
      </Menu.Dropdown>
    </Menu>
  )
}

/** Pages stay inside the sheet, which takes the height of the one that is open. */
export const WithPages: Story = {
  render: (args) => <Pages onPick={args.onPick} />,
  play: async ({ args, canvasElement, userEvent }) => {
    await userEvent.click(within(canvasElement).getByRole('button'))
    const menu = await standing(canvasElement)
    const { height } = menu.getBoundingClientRect()
    await userEvent.click(within(menu).getByRole('menuitem', { name: 'Monitor' }))
    await within(menu).findByRole('menuitem', { name: 'All chapters' })
    await waitFor(() => expect(menu.getBoundingClientRect().height).toBeLessThan(height))
    await expect(menu.scrollWidth).toBe(menu.clientWidth)
    await userEvent.click(within(menu).getByRole('menuitem', { name: 'All chapters' }))
    await expect(args.onPick).toHaveBeenCalledWith('all')
  },
}
