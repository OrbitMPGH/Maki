import { http, HttpResponse } from 'msw'
import { api, failApi, spyJson } from '@sb/mocks/api'
import { continueReading } from '@sb/mocks/home'
import { bodyOf, calledWith, clickBtn, clickRole, fn, goneRole, seeRoles, seeText, type ClickUser, type Meta, type Scope, type StoryObj } from '@sb/storyHelpers'
import { ReadingCardMenu } from './ReadingCardMenu'

const meta = { component: ReadingCardMenu, tags: ['ai-generated'], args: { item: continueReading[0], className: '', variant: 'default', size: 36 }, parameters: { layout: 'centered' } } satisfies Meta<typeof ReadingCardMenu>
export default meta
type Story = StoryObj<typeof meta>
const hideRequested = fn()
const statusRequested = fn()
const openMenu = async (canvas: Scope, user: ClickUser, el: HTMLElement) => { await clickBtn(canvas, user, 'More options for Lanterns Over Kasumi'); return bodyOf(el) }
const statusStory = (label: string, readingStatus: string): Story => ({
  parameters: { msw: [spyJson<{ status: string }>('put', '/series/:seriesId/reading-status', (b, p) => statusRequested(String(p.seriesId), b.status), { readingStatus })] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickRole(await openMenu(canvas, userEvent, canvasElement), userEvent, 'menuitem', label)
    await calledWith(statusRequested, '1', readingStatus)
  },
})
export const Default: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => { await seeRoles(await openMenu(canvas, userEvent, canvasElement), 'menuitem', 'Open series', 'Remove from Continue reading') },
}
export const FloatingOverCover: Story = { args: { variant: 'filled', size: 28 } }
export const RemoveShowsUndo: Story = {
  parameters: { msw: [http.post(api('/home/reading/:seriesId/hide'), ({ params }) => { hideRequested(String(params.seriesId)); return new HttpResponse(null, { status: 204 }) })] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const b = await openMenu(canvas, userEvent, canvasElement)
    await clickRole(b, userEvent, 'menuitem', 'Remove from Continue reading')
    await seeText(b, /Removed Lanterns Over Kasumi/)
    await calledWith(hideRequested, '1')
    await clickBtn(b, userEvent, 'Undo')
    await goneRole(b, 'button', 'Undo')
  },
}
export const PutOnHold = statusStory('Put on hold', 'OnHold')
export const Drop = statusStory('Drop', 'Dropped')
export const RemoveFails: Story = {
  parameters: { msw: [failApi('post', '/home/reading/:seriesId/hide', 500, 'Database is locked')] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const b = await openMenu(canvas, userEvent, canvasElement)
    await clickRole(b, userEvent, 'menuitem', 'Remove from Continue reading')
    await seeText(b, /Could not remove Lanterns Over Kasumi/)
  },
}
