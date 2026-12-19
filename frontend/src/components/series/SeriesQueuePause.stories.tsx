import type { ReactNode } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { Menu } from '@mantine/core'
import { api, getJson, spyJson } from '../../../.storybook/mocks/api'
import { noPause, pausedSeriesAndDisk } from '../../../.storybook/mocks/operations/queue'
import { bodyOf, calledWith, clickBtn, clickRole, noRole, seeRole } from '../../../.storybook/storyHelpers'
import { SeriesPausedButton, SeriesPauseMenuItem } from './SeriesQueuePause'

const meta = { component: SeriesPausedButton, tags: ['ai-generated'], parameters: { layout: 'padded' }, args: { seriesId: 9 } } satisfies Meta<typeof SeriesPausedButton>
export default meta
type Story = StoryObj<typeof meta>

const [onResume, onPause] = [fn(), fn()]
const renderMenu = (extra?: ReactNode) => () => (
  <Menu opened>
    <Menu.Target><button type="button">Download options</button></Menu.Target>
    <Menu.Dropdown>{extra}<SeriesPauseMenuItem seriesId={9} /></Menu.Dropdown>
  </Menu>
)

export const Paused: Story = {
  parameters: {
    msw: [
      getJson('/queue/pause', pausedSeriesAndDisk),
      http.delete(api('/queue/pause/series/:id'), ({ params }) => { onResume(Number(params.id)); return HttpResponse.json(noPause) }),
    ],
  },
  beforeEach: () => onResume.mockClear(),
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Resume downloads')
    await calledWith(onResume, 9)
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Resume downloads' })).toBeNull())
  },
}
export const Running: Story = {
  play: async ({ canvas }) => { await new Promise((r) => setTimeout(r, 200)); await noRole(canvas, 'button', 'Resume downloads') },
}
export const ReaderSeesNoMenuItem: Story = {
  parameters: { auth: 'reader' }, render: renderMenu(<Menu.Item>Next 10 chapters</Menu.Item>),
  play: async ({ canvasElement }) => {
    const body = bodyOf(canvasElement)
    await seeRole(body, 'menuitem', 'Next 10 chapters')
    await noRole(body, 'menuitem', 'Pause downloads for this series')
  },
}
export const MenuItemPauses: Story = {
  parameters: { msw: [spyJson('put', '/queue/pause/series', (body) => onPause(body), pausedSeriesAndDisk)] },
  beforeEach: () => onPause.mockClear(), render: renderMenu(),
  play: async ({ canvasElement, userEvent }) => {
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitem', 'Pause downloads for this series')
    await calledWith(onPause, { seriesId: 9 })
  },
}
