import type { Meta, StoryObj } from '@storybook/react-vite'
import { seeRole, seeText, textPlay } from '../../.storybook/storyHelpers'
import { SectionErrorBoundary } from './SectionErrorBoundary'

function Broken(): never { throw new Error('Malformed rail payload') }
const meta = { component: SectionErrorBoundary, tags: ['ai-generated'], parameters: { layout: 'padded' }, args: { children: <Broken /> } } satisfies Meta<typeof SectionErrorBoundary>
export default meta
type Story = StoryObj<typeof meta>

export const NamesTheSection: Story = {
  args: { label: 'Recently added' },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load Recently added"); await seeRole(canvas, 'button', 'Retry') },
}
export const WithoutALabel: Story = { play: textPlay("Couldn't load this section") }
export const RendersChildren: Story = { args: { label: 'Recently added', children: <p>Rail content</p> }, play: textPlay('Rail content') }
