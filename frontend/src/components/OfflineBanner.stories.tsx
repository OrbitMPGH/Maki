import { useEffect } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { noRole } from '../../.storybook/storyHelpers'
import { getConnectivity, onConnectivityChange, setConnectivity } from '../lib/connectivity'
import { OfflineBanner } from './OfflineBanner'

function ForceOffline({ children }: { children: React.ReactNode }) {
  useEffect(() => {
    const pin = () => { if (getConnectivity() === 'online') setConnectivity('offline') }
    pin()
    const stop = onConnectivityChange(pin)
    return () => { stop(); setConnectivity('online') }
  }, [])
  return <>{children}</>
}

const meta = { component: OfflineBanner, tags: ['ai-generated'], parameters: { layout: 'padded' } } satisfies Meta<typeof OfflineBanner>
export default meta
type Story = StoryObj<typeof meta>

export const Offline: Story = {
  decorators: [(Story) => <ForceOffline><Story /></ForceOffline>],
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('status')).toHaveTextContent("You're offline"))
    await waitFor(() => expect(canvas.getByRole('link', { name: 'Offline reading' })).toHaveAttribute('href', '/settings?tab=reading&s=offline-reading'))
  },
}
export const Online: Story = { play: async ({ canvas }) => { await noRole(canvas, 'status') } }
