import { http, HttpResponse } from 'msw'
import { api } from '@sb/mocks/api'
import { settingsMsw } from '@sb/mocks/settings'
import { clickBtn, expect, openDialog, seeRole, seeText, wf, withMaxWidth, type Meta, type StoryObj } from '@sb/storyHelpers'
import { LogsSection } from './LogsSection'

const meta = { component: LogsSection, tags: ['ai-generated'], parameters: { layout: 'padded', msw: settingsMsw() }, decorators: [withMaxWidth(860)] } satisfies Meta<typeof LogsSection>

export default meta
type Story = StoryObj<typeof meta>
export const Card: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const keep = await canvas.findByRole('textbox', { name: 'Files to keep' })
    await wf(() => expect(keep).toHaveValue('7'))
    await wf(() => expect(canvasElement.querySelector('.mono-value')).toHaveTextContent('/config/logs'))
    await userEvent.clear(keep)
    await userEvent.type(keep, '14')
    await seeRole(canvas, 'button', 'Save')
  },
}
export const Viewer: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dlg = await openDialog(canvas, userEvent, 'Open log viewer', 'Logs', canvasElement)
    await seeText(dlg, 'Maki 0.40.0 started')
    await clickBtn(dlg, userEvent, 'Show details')
    await seeText(dlg, /not enough space on the disk/, '4 lines')
  },
}
export const ViewerRecoversFromAFailedFirstLoad: Story = {
  parameters: { msw: settingsMsw(http.get(api('/logs/live'), () => HttpResponse.json({ error: 'Busy' }, { status: 500 }), { once: true })) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dlg = await openDialog(canvas, userEvent, 'Open log viewer', 'Logs', canvasElement)
    await expect(await dlg.findByText('Maki 0.40.0 started', {}, { timeout: 8000 })).toBeVisible()
  },
}
