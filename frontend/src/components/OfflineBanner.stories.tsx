import { useEffect } from 'react'
import { expect, noRole, roleAttr, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { getConnectivity, onConnectivityChange, setConnectivity } from '@/lib/connectivity'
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
    await wf(() => expect(canvas.getByRole('status')).toHaveTextContent("You're offline"))
    await roleAttr(canvas, 'link', 'Offline reading', 'href', '/settings?tab=reading&s=offline-reading')
  },
}
export const Online: Story = { play: async ({ canvas }) => { await noRole(canvas, 'status') } }
