import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { seeRole, textPlay } from '../../.storybook/storyHelpers'
import { RouteErrorBoundary } from './RouteErrorBoundary'

function BrokenPage(): never { throw new Error('Series 14 has no title') }

const meta = { component: RouteErrorBoundary, tags: ['ai-generated'], parameters: { layout: 'fullscreen' } } satisfies Meta<typeof RouteErrorBoundary>
export default meta
type Story = StoryObj<typeof meta>

export const Healthy: Story = { args: { children: <p style={{ padding: 24 }}>The page rendered normally.</p> }, play: textPlay('The page rendered normally.') }
export const ChildThrows: Story = {
  args: { children: <BrokenPage /> },
  play: async ({ canvas }) => {
    await seeRole(canvas, 'heading', 'This page hit an error'); await seeRole(canvas, 'button', 'Reload')
    await waitFor(() => expect(canvas.getByRole('link', { name: 'Go to start page' })).toHaveAttribute('href', '/'))
  },
}
