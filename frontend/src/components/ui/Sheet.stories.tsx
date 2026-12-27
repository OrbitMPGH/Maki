import { useEffect, useState, type ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { Button, Stack, Text, TextInput } from '@mantine/core'
import { expect, fn, waitFor, within } from 'storybook/test'
import { onPhone, swipeDown } from '../../../.storybook/phone'
import { setA11yPref } from '../../lib/a11yPrefs'
import { Modal } from './Modal'
import { ModalFooter, ModalHeading } from './ModalShell'
import { Sheet } from './Sheet'

const Rows = ({ count }: { count: number }) => (
  <Stack gap="sm">
    {Array.from({ length: count }, (_, i) => (
      <Text key={i} size="sm">
        Chapter {i + 1}
      </Text>
    ))}
  </Stack>
)

/** Holds the sheet closed for one commit, as `LazyOverlay` does. */
function Demo({ onClose, ...props }: ComponentProps<typeof Sheet>) {
  const [opened, setOpened] = useState(false)
  useEffect(() => setOpened(true), [])
  return (
    <Sheet
      {...props}
      opened={opened}
      onClose={() => {
        onClose()
        setOpened(false)
      }}
    />
  )
}

const meta = {
  component: Demo,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn(), title: 'Lanterns Over Kasumi', children: <Rows count={4} /> },
  ...onPhone(),
} satisfies Meta<typeof Demo>

export default meta
type Story = StoryObj<typeof meta>

const bodyOf = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)
const standing = async (canvasElement: HTMLElement) => {
  const sheet = await bodyOf(canvasElement).findByRole('dialog')
  await waitFor(() => expect(Math.round(sheet.getBoundingClientRect().bottom)).toBe(window.innerHeight))
  return sheet
}

export const Short: Story = {
  play: async ({ args, canvasElement }) => {
    const sheet = await standing(canvasElement)
    await expect(sheet.getBoundingClientRect().width).toBe(390)
    await expect(sheet.getBoundingClientRect().height).toBeLessThan(400)
    // Far enough to move, too short for a flick.
    swipeDown(sheet.querySelector('.sheet-grip')!, 30)
    await waitFor(() => expect(sheet.style.translate).toBe(''))
    await expect(args.onClose).not.toHaveBeenCalled()
    swipeDown(sheet.querySelector('.sheet-grip')!, 500)
    await waitFor(() => expect(args.onClose).toHaveBeenCalledOnce())
  },
}

export const Long: Story = {
  args: { children: <Rows count={60} /> },
  play: async ({ args, canvasElement }) => {
    const sheet = await standing(canvasElement)
    await expect(Math.round(sheet.getBoundingClientRect().height)).toBe(Math.round(window.innerHeight * 0.9))
    const body = sheet.querySelector('.utility-modal-body')!
    body.scrollTop = 200
    swipeDown(within(sheet).getByText('Chapter 10'), 500)
    await expect(args.onClose).not.toHaveBeenCalled()
    await expect(sheet.querySelector('.utility-modal-close')).toBeVisible()
  },
}

export const WithFooter: Story = {
  args: {
    footer: (
      <>
        <Button variant="default">Cancel</Button>
        <Button>Download chapters</Button>
      </>
    ),
  },
  play: async ({ canvasElement }) => {
    const sheet = await standing(canvasElement)
    const [cancel, main] = ['Cancel', 'Download chapters'].map((name) => within(sheet).getByRole('button', { name }).getBoundingClientRect())
    await expect(cancel.height).toBeGreaterThanOrEqual(48)
    await expect(Math.round(main.top)).toBe(Math.round(cancel.top))
    await expect(main.width / cancel.width).toBeGreaterThan(1.9)
  },
}

export const ThreeButtons: Story = {
  args: {
    footer: (
      <>
        <Button variant="subtle">Reset</Button>
        <Button variant="default">Cancel</Button>
        <Button>Save</Button>
      </>
    ),
  },
  play: async ({ canvasElement }) => {
    const sheet = await standing(canvasElement)
    const at = (name: string) => within(sheet).getByRole('button', { name }).getBoundingClientRect()
    await expect(Math.round(at('Reset').top)).toBe(Math.round(at('Cancel').top))
    await expect(at('Save').top).toBeGreaterThan(at('Cancel').bottom)
    await expect(at('Save').width).toBeGreaterThan(at('Cancel').width * 1.9)
  },
}

/** What the phone bar needs: the strip below stays free, and the title is only read out. */
export const AboveTheBar: Story = {
  args: { bottomInset: '56px', titleHidden: true },
  play: async ({ canvasElement }) => {
    const sheet = await bodyOf(canvasElement).findByRole('dialog', { name: 'Lanterns Over Kasumi' })
    await waitFor(() => expect(Math.round(sheet.getBoundingClientRect().bottom)).toBe(window.innerHeight - 56))
    await expect(document.querySelector('.mantine-Modal-overlay')!.getBoundingClientRect().bottom).toBe(window.innerHeight - 56)
  },
}

function Two({ onLower, onUpper }: { onLower: () => void; onUpper: () => void }) {
  const [upper, setUpper] = useState(false)
  return (
    <Modal opened onClose={onLower} title={<ModalHeading title="Root folder rules" />}>
      <Rows count={12} />
      <ModalFooter>
        <Button onClick={() => setUpper(true)}>Add rule</Button>
      </ModalFooter>
      <Modal
        opened={upper}
        onClose={() => {
          onUpper()
          setUpper(false)
        }}
        title={<ModalHeading title="New rule" />}
      >
        <TextInput label="Name" />
      </Modal>
    </Modal>
  )
}

/** The upper one asks, and the lower one stays where it is. */
export const OverAnother: Story = {
  args: { onClose: fn() },
  render: (args) => <Two onLower={args.onClose} onUpper={fn()} />,
  play: async ({ args, canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement)
    const lower = await body.findByRole('dialog', { name: 'Root folder rules' })
    const { top } = lower.getBoundingClientRect()
    await userEvent.click(await body.findByRole('button', { name: 'Add rule' }))
    const upper = await body.findByRole('dialog', { name: 'New rule' })
    await userEvent.type(within(upper).getByRole('textbox', { name: 'Name' }), 'Webtoons')
    await waitFor(() => expect(Math.round(upper.getBoundingClientRect().bottom)).toBe(window.innerHeight))
    swipeDown(upper.querySelector('.sheet-grip')!, 500)
    await body.findByRole('dialog', { name: 'Discard what you typed?' })
    await expect(lower.getBoundingClientRect().top).toBe(top)
    await userEvent.click(body.getByRole('button', { name: 'Discard' }))
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'New rule' })).toBeNull())
    await expect(args.onClose).not.toHaveBeenCalled()
  },
}

export const RightToLeftText: Story = {
  args: { title: 'إدارة العلامات', footer: WithFooter.args!.footer },
  beforeEach: () => () => {
    document.documentElement.dir = 'ltr'
  },
  play: async ({ canvasElement }) => {
    document.documentElement.dir = 'rtl'
    const sheet = await standing(canvasElement)
    await waitFor(() =>
      expect(sheet.querySelector('.utility-modal-close')!.getBoundingClientRect().left).toBeLessThan(100),
    )
  },
}

export const ReducedMotion: Story = {
  beforeEach: () => setA11yPref('reduceMotion', 'always'),
  play: async ({ args, canvasElement }) => {
    const sheet = await standing(canvasElement)
    await expect(sheet.style.transform).toBe('')
    swipeDown(sheet.querySelector('.sheet-grip')!, 500)
    await waitFor(() => expect(args.onClose).toHaveBeenCalledOnce())
  },
}

/** To look at with forced colours on: the grip and the sheet's top have a border then. */
export const ForcedColors: Story = {
  play: async ({ canvasElement }) => {
    const sheet = await standing(canvasElement)
    await expect(sheet.querySelector('.sheet-grip')).toBeVisible()
  },
}
