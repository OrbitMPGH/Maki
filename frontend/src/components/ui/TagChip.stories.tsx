import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { TagChip } from './TagChip'

const meta = {
  component: TagChip,
  tags: ['ai-generated'],
} satisfies Meta<typeof TagChip>

export default meta
type Story = StoryObj<typeof meta>

export const Plain: Story = {
  args: { children: 'Romance' },
}

export const WithDot: Story = {
  args: { children: 'Action', dot: 'var(--danger)' },
}

export const Small: Story = {
  args: { children: 'Isekai', size: 'sm' },
}

export const WithCount: Story = {
  args: { children: 'Missing', count: 12, active: true, onClick: fn() },
}

export const Toggle: Story = {
  args: { children: 'Comedy', active: false, onClick: fn() },
  play: async ({ args, canvas, userEvent }) => {
    const chip = await canvas.findByRole('button', { name: /comedy/i })
    await waitFor(() => expect(chip).toHaveAttribute('aria-pressed', 'false'))
    await userEvent.click(chip)
    await expect(args.onClick).toHaveBeenCalledOnce()
  },
}

export const Active: Story = {
  args: { children: 'Comedy', active: true, onClick: fn() },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /comedy/i, pressed: true })).toHaveAttribute('data-active')
  },
}

/** Tab reaches the chip, it shows the focus ring, and Space and Enter toggle it. */
export const KeyboardFocus: Story = {
  args: { children: 'Comedy', active: false, onClick: fn() },
  play: async ({ args, canvas, userEvent }) => {
    const chip = await canvas.findByRole('button', { name: /comedy/i })
    await userEvent.tab()
    await expect(chip).toHaveFocus()
    await expect(getComputedStyle(chip).outlineStyle).toBe('solid')
    await userEvent.keyboard(' ')
    await userEvent.keyboard('{Enter}')
    await expect(args.onClick).toHaveBeenCalledTimes(2)
  },
}

export const AsLink: Story = {
  args: { children: 'Drama', href: '/library?tag=drama' },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('link', { name: /drama/i })).toHaveAttribute('href', '/library?tag=drama'))
  },
}

export const CssCheck: Story = {
  args: { children: 'Fantasy' },
  play: async ({ canvas }) => {
    const chip = (await canvas.findByText('Fantasy')).closest('.tag-chip')!
    // theme.css gives .tag-chip `padding: 3px 10px` and a 1px border; unset if theme.css did not load.
    await expect(getComputedStyle(chip).paddingLeft).toBe('10px')
    await expect(getComputedStyle(chip).borderTopWidth).toBe('1px')
  },
}
