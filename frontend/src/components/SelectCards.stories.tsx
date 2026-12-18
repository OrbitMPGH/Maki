import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { SelectCards } from './SelectCards'

const options = [
  { value: 'off', title: 'Off', subtitle: 'Titles only' },
  { value: 'base', title: 'Base', subtitle: 'About 150 MB of RAM' },
  { value: 'large', title: 'Large', subtitle: 'Better matches, slower' },
]

const meta = {
  component: SelectCards<string>,
  tags: ['ai-generated'],
  args: { options, value: 'base', onChange: () => {}, fillLeft: false },
  render: function Render(args) {
    const [value, setValue] = useState(args.value)
    return <SelectCards {...args} value={value} onChange={setValue} />
  },
} satisfies Meta<typeof SelectCards<string>>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /Base/ })).toHaveAttribute('aria-pressed', 'true'))
    await userEvent.click(await canvas.findByRole('button', { name: /Large/ }))
    await waitFor(() => expect(canvas.getByRole('button', { name: /Large/ })).toHaveAttribute('aria-pressed', 'true'))
    await waitFor(() => expect(canvas.getByRole('button', { name: /Base/ })).toHaveAttribute('aria-pressed', 'false'))
  },
}

export const FillLeft: Story = {
  args: { fillLeft: true, value: 'large' },
  play: async ({ canvas }) => {
    // Included tiles take a solid edge, so none reads as a stray focus ring.
    const off = await canvas.findByRole('button', { name: /Off/ })
    await expect(off).toHaveAttribute('data-included')
    await expect(getComputedStyle(off).borderTopStyle).toBe('solid')
  },
}

/** Tab reaches each tile with the shared focus ring, and Space picks it. */
export const Keyboard: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.tab()
    const off = canvas.getByRole('button', { name: /Off/ })
    await expect(off).toHaveFocus()
    await expect(getComputedStyle(off).outlineStyle).toBe('solid')
    await expect(getComputedStyle(off).outlineOffset).toBe('2px')
    await userEvent.tab()
    await userEvent.tab()
    await userEvent.keyboard(' ')
    await waitFor(() => expect(canvas.getByRole('button', { name: /Large/ })).toHaveAttribute('aria-pressed', 'true'))
  },
}

export const Disabled: Story = {
  args: { disabled: true },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /Off/ })).toBeDisabled())
  },
}

/** Three tiles on a phone stack one per row instead of leaving the third alone at half width. */
export const OddCountOnPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  decorators: [
    (Story) => (
      <div style={{ width: 360 }}>
        <Story />
      </div>
    ),
  ],
  play: async ({ canvas }) => {
    const tiles = await canvas.findAllByRole('button')
    await waitFor(() => expect(tiles).toHaveLength(3))
    await waitFor(() => {
      const widths = tiles.map((tile) => Math.round(tile.getBoundingClientRect().width))
      expect(new Set(widths).size).toBe(1)
    })
  },
}

/** Four tiles on a phone sit two by two. */
export const EvenCountOnPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  args: { options: [...options, { value: 'xl', title: 'Extra large', subtitle: 'Best matches, slowest' }] },
  decorators: [
    (Story) => (
      <div style={{ width: 360 }}>
        <Story />
      </div>
    ),
  ],
  play: async ({ canvas }) => {
    const tiles = await canvas.findAllByRole('button')
    await waitFor(() => expect(tiles).toHaveLength(4))
    await waitFor(() => expect(tiles[0].getBoundingClientRect().top).toBe(tiles[1].getBoundingClientRect().top))
    await waitFor(() => expect(tiles[2].getBoundingClientRect().top).toBeGreaterThan(tiles[1].getBoundingClientRect().top))
  },
}

/** A locked picker dims every tile, the chosen one a little less. */
export const DisabledDimsTheChoiceToo: Story = {
  args: { disabled: true },
  play: async ({ canvas }) => {
    await waitFor(() => expect(getComputedStyle(canvas.getByRole('button', { name: /Base/ })).opacity).toBe('0.8'))
    await waitFor(() => expect(getComputedStyle(canvas.getByRole('button', { name: /Off/ })).opacity).toBe('0.6'))
  },
}
