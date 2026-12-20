import { expect, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { Text, Title } from '@mantine/core'
import { Panel } from './Panel'
import { SurfaceFrame } from './SurfaceFrame'

const meta = {
  component: SurfaceFrame, tags: ['ai-generated'], parameters: { layout: 'fullscreen' },
  args: { children: <><Title order={1}>Library</Title><Panel mt="md"><Text size="sm">The frame sets the page width and rhythm; the content inside is up to the page.</Text></Panel></> },
} satisfies Meta<typeof SurfaceFrame>

export default meta
type Story = StoryObj<typeof meta>
export const WideStandard: Story = {
  play: async ({ canvasElement }) => { await wf(() => expect(canvasElement.querySelector('.surface-frame')).toHaveClass('surface-frame--wide', 'surface-frame--standard')) },
}
export const FullWidth: Story = { args: { width: 'full' } }
export const Editorial: Story = {
  args: { pageStyle: 'editorial' },
  play: async ({ canvasElement }) => { await wf(() => expect(canvasElement.querySelector('.surface-frame')).toHaveAttribute('data-page-style', 'editorial')) },
}
export const Operational: Story = { args: { pageStyle: 'operational', width: 'full' } }
