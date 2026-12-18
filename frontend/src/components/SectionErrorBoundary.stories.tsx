import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { SectionErrorBoundary } from './SectionErrorBoundary'

function Broken(): never {
  throw new Error('Malformed rail payload')
}

const meta = {
  component: SectionErrorBoundary,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  args: { children: <Broken /> },
} satisfies Meta<typeof SectionErrorBoundary>

export default meta
type Story = StoryObj<typeof meta>

/** A labelled section names itself in the notice, so a page of rails says which one failed. */
export const NamesTheSection: Story = {
  args: { label: 'Recently added' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load Recently added")).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const WithoutALabel: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load this section")).toBeVisible()
  },
}

export const RendersChildren: Story = {
  args: { label: 'Recently added', children: <p>Rail content</p> },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Rail content')).toBeVisible()
  },
}
