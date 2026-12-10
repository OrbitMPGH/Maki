import { lazy, useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { Button } from '@mantine/core'
import { expect, fn, waitFor, within } from 'storybook/test'
import { LazyOverlay } from './LazyOverlay'

const Loads = lazy(async () => ({ default: () => <div role="dialog" aria-label="Loaded overlay">Loaded</div> }))
const Fails = lazy(() => Promise.reject(new Error('Failed to fetch dynamically imported module')))

function Host({ failing, onFailed }: { failing: boolean; onFailed: () => void }) {
  const [open, setOpen] = useState(false)
  const Overlay = failing ? Fails : Loads
  return (
    <>
      <Button onClick={() => setOpen(true)}>Open</Button>
      <LazyOverlay
        open={open}
        onFailed={() => {
          onFailed()
          setOpen(false)
        }}
      >
        {() => (open ? <Overlay /> : null)}
      </LazyOverlay>
    </>
  )
}

const meta = {
  component: Host,
  tags: ['ai-generated'],
  args: { failing: false, onFailed: fn() },
  parameters: { layout: 'centered' },
} satisfies Meta<typeof Host>

export default meta
type Story = StoryObj<typeof meta>

export const Opens: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Open' }))
    await expect(await canvas.findByRole('dialog', { name: 'Loaded overlay' })).toBeVisible()
  },
}

export const ChunkFails: Story = {
  args: { failing: true },
  play: async ({ canvas, canvasElement, args, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Open' }))
    await expect(await within(canvasElement.ownerDocument.body).findByText(/didn't load/)).toBeVisible()
    await waitFor(() => expect(args.onFailed).toHaveBeenCalled())
  },
}
