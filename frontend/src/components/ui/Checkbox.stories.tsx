import { Checkbox, Stack } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'

const STATES = [
  { label: 'Empty' },
  { label: 'Ticked', checked: true },
  { label: 'Some of them', indeterminate: true },
  { label: 'Something is wrong', error: true },
]

/** Mantine's tick box in the app's colours (theme.css). An empty one shows no tick, disabled or not. */
const meta = {
  component: Checkbox,
  parameters: { layout: 'padded' },
  render: () => (
    <Stack>
      {[false, true].flatMap((disabled) =>
        STATES.map(({ label, ...state }) => (
          <Checkbox key={`${label}${disabled}`} label={disabled ? `${label}, disabled` : label} disabled={disabled} readOnly {...state} />
        )),
      )}
    </Stack>
  ),
  play: async ({ canvas }) => {
    const shown = (name: string) =>
      getComputedStyle(canvas.getByRole('checkbox', { name }).parentElement!.querySelector('.mantine-Checkbox-icon')!).opacity
    for (const end of ['', ', disabled']) {
      await expect(shown(`Empty${end}`)).toBe('0')
      await expect(shown(`Something is wrong${end}`)).toBe('0')
      await expect(shown(`Ticked${end}`)).toBe('1')
      await expect(shown(`Some of them${end}`)).toBe('1')
    }
  },
} satisfies Meta<typeof Checkbox>

export default meta
type Story = StoryObj<typeof meta>

export const AllStates: Story = {}

export const LargerControls: Story = {
  beforeEach: () => {
    document.documentElement.dataset.targets = 'large'
    return () => {
      delete document.documentElement.dataset.targets
    }
  },
}
