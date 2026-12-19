import { useState } from 'react'
import { Button, Modal } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { Route, Routes, useNavigate } from 'react-router-dom'
import { bodyOf, clickBtn, dialogOf, route, seeRole, type ClickUser, type Scope } from '../../../.storybook/storyHelpers'
import { KeptPages } from './KeptPages'

function MockDiscoverWithModal() {
  const [opened, setOpened] = useState(false)
  const navigate = useNavigate()
  return (
    <div>
      <h1>Discover</h1>
      <Button onClick={() => setOpened(true)}>Open detail modal</Button>
      <Modal opened={opened} onClose={() => setOpened(false)} title="Series details" zIndex={1000} transitionProps={{ duration: 200, transition: 'fade-down' }}>
        <Button onClick={() => { setOpened(false); window.setTimeout(() => navigate('/series/1'), 40) }}>Go to series</Button>
        <Button onClick={() => navigate('/series/1')}>Leave with modal open</Button>
      </Modal>
    </div>
  )
}
function MockSeriesPage() {
  const [clicks, setClicks] = useState(0)
  const navigate = useNavigate()
  return <div><h1>Series page</h1><Button onClick={() => setClicks((c) => c + 1)}>Series action ({clicks})</Button><Button onClick={() => navigate('/discover')}>Back to Discover</Button></div>
}
const Harness = () => (
  <><KeptPages homeEnabled={false} Discover={MockDiscoverWithModal} /><Routes><Route path="/discover/:tab?" element={null} /><Route path="/series/:id" element={<MockSeriesPage />} /></Routes></>
)
const meta = { title: 'Layout/KeptPages', component: Harness, tags: ['ai-generated'], parameters: { realMotion: true, ...route('/discover') } } satisfies Meta<typeof Harness>
export default meta
type Story = StoryObj<typeof meta>

async function roundTrip(canvas: Scope, el: HTMLElement, user: ClickUser, leaveBtn: string) {
  await clickBtn(canvas, user, 'Open detail modal')
  await clickBtn(await dialogOf('Series details', el), user, leaveBtn)
  await canvas.findByRole('heading', { name: 'Series page' })
  await clickBtn(canvas, user, 'Series action (0)')
  await seeRole(canvas, 'button', 'Series action (1)')
  await clickBtn(canvas, user, 'Back to Discover')
  await canvas.findByRole('heading', { name: 'Discover' })
}
export const ClosingModalDoesNotBlockNextRoute: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await roundTrip(canvas, canvasElement, userEvent, 'Go to series')
    await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog', { name: 'Series details' })).toBeNull())
    await waitFor(() => expect(canvasElement.ownerDocument.querySelector('.mantine-Modal-overlay')).toBeNull())
  },
}
export const OpenModalHidesWhileAway: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await roundTrip(canvas, canvasElement, userEvent, 'Leave with modal open')
    await seeRole(bodyOf(canvasElement), 'dialog', 'Series details')
  },
}
