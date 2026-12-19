import type { Meta, StoryObj } from '@storybook/react-vite'
import { Button, Group, Text } from '@mantine/core'
import { expect, userEvent, waitFor, within } from 'storybook/test'
import { bodyOf, clickBtn, noText } from '../../.storybook/storyHelpers'
import { notifications } from './toast'
import { setA11yPref, toastDuration } from './a11yPrefs'

const DEMOS = [
  ['Success', 'Saved', 'var(--ok)'],
  ['Error', 'Could not reach the server.', 'var(--danger)'],
  ['Warning', 'MangaDex is rate limiting requests.', 'var(--warn)'],
  ['Info', 'Library scan started.'],
] as const

const meta: Meta = {
  title: 'Lib/Toasts',
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  render: () => <Group gap="xs">{DEMOS.map(([label, message, color]) => <Button key={label} variant="default" onClick={() => notifications.show({ message, color })}>{label}</Button>)}</Group>,
}

export default meta
type Story = StoryObj

export const Tones: Story = {
  play: async ({ canvas }) => {
    for (const [name] of DEMOS) await clickBtn(canvas, userEvent, name)
    await bodyOf().findByText('Library scan started.')
    await waitFor(() => expect(document.querySelectorAll('.maki-toast')).toHaveLength(4))
    await waitFor(() => expect(bodyOf().getAllByRole('alert')).toHaveLength(1))
  },
}

export const WithTitle: Story = {
  play: async () => {
    notifications.show({ title: 'First chapter ready', message: 'Chapter 1 of Kitchen Witch Diaries is ready to read.', color: 'var(--ok)', autoClose: false })
    await bodyOf().findByText('First chapter ready')
  },
}

export const UndoAction: Story = {
  play: async () => {
    const id = notifications.show({
      autoClose: 8000,
      message: <Group gap="xs" wrap="wrap"><Text size="sm">Hidden from recommendations.</Text><Button size="xs" variant="subtle" onClick={() => notifications.show({ message: 'Restored.', color: 'var(--ok)' })}>Undo</Button></Group>,
    })
    await clickBtn(bodyOf(), userEvent, 'Undo')
    await bodyOf().findByText('Restored.')
    notifications.hide(id)
  },
}

export const LoadingThenDone: Story = {
  play: async () => {
    notifications.show({ id: 'job', loading: true, autoClose: false, message: 'Rebuilding missing images…' })
    await bodyOf().findByText('Rebuilding missing images…')
    notifications.update({ id: 'job', color: 'var(--ok)', message: 'Rebuilt 12 images.' })
    await bodyOf().findByText('Rebuilt 12 images.')
    await waitFor(() => noText(bodyOf(), 'Rebuilding missing images…'))
  },
}

export const ClosedByButton: Story = {
  play: async () => {
    let closed = false
    notifications.show({ message: 'Close me', autoClose: false, onClose: () => { closed = true } })
    await userEvent.click(within((await bodyOf().findByText('Close me')).closest<HTMLElement>('.maki-toast')!).getByRole('button'))
    await waitFor(() => noText(bodyOf(), 'Close me'))
    await waitFor(() => expect(closed).toBe(true))
  },
}

export const UntilDismissed: Story = {
  beforeEach: () => setA11yPref('toastTiming', 'persist'),
  play: async () => {
    notifications.show({ message: 'Copied link.', color: 'var(--ok)', autoClose: 100 })
    await bodyOf().findByText('Copied link.')
    await new Promise((r) => setTimeout(r, 300))
    await expect(bodyOf().getByText('Copied link.')).toBeInTheDocument()
  },
}

export const LongerTiming: Story = {
  beforeEach: () => setA11yPref('toastTiming', 'longer'),
  play: async () => {
    await expect(toastDuration(6000)).toBe(15_000)
    await expect(toastDuration(6000, 30_000)).toBe(75_000)
    setA11yPref('toastTiming', 'standard')
    await expect(toastDuration(6000, 30_000)).toBe(30_000)
  },
}

export const Stacked: Story = {
  play: async () => {
    for (const opts of [
      { message: 'Added Kitchen Witch Diaries.', color: 'var(--ok)' },
      { message: 'Searching 4 sources…', loading: true },
      { message: 'Could not reach WeebCentral.', color: 'var(--danger)' },
      { message: 'Queued 12 chapters.', color: 'var(--ok)' },
    ]) notifications.show({ ...opts, autoClose: false })
    await bodyOf().findByText('Queued 12 chapters.')
  },
}
