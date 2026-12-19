import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, getFail, getHang, getJson } from '../../../.storybook/mocks/api'
import { animeResumeAllPage, animeResumeItems } from '../../../.storybook/mocks/home'
import { bodyOf, calledWith, clickBtn, clickRole, seeRole, seeText } from '../../../.storybook/storyHelpers'
import { AnimeResumeExpandModal, AnimeResumeRail } from './AnimeResumeRail'

const meta = {
  component: AnimeResumeRail, tags: ['ai-generated'], args: { items: animeResumeItems, onOpen: fn() }, parameters: { layout: 'padded' },
} satisfies Meta<typeof AnimeResumeRail>
export default meta
type Story = StoryObj<typeof meta>

const renderModal: Story['render'] = (args) => <AnimeResumeExpandModal opened onClose={fn()} onOpen={args.onOpen} />
const dismissed = new Set<number>()

export const Default: Story = {
  play: async ({ canvas }) => { await waitFor(() => expect(canvas.getByRole('link', { name: /Clockwork Tea House/ })).toHaveAttribute('href', '/series/7')) },
}
export const OpensCatalogueEntry: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, /View and add The Salt Cartographer/)
    await calledWith(args.onOpen, animeResumeItems[3].catalogue)
  },
}
export const HideUntilNewSeason: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await clickBtn(canvas, userEvent, 'More options for Clockwork Tea House')
    await clickRole(b, userEvent, 'menuitem', 'Hide until a new season')
    await seeText(b, /Hid Clockwork Tea House\. It comes back when you finish a new season\./)
    await seeRole(b, 'button', 'Undo')
  },
}
export const NotReadingFromExpandedModal: Story = {
  beforeEach: () => dismissed.clear(),
  parameters: {
    msw: [
      getJson('/home/from-anime', () => { const items = animeResumeAllPage.items.filter((i) => !dismissed.has(i.mangaBakaId)); return { items, total: items.length } }),
      http.post(api('/home/from-anime/:mangaBakaId/dismiss'), ({ params }) => { dismissed.add(Number(params.mangaBakaId)); return new HttpResponse(null, { status: 204 }) }),
    ],
  },
  render: renderModal,
  play: async ({ canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await clickBtn(b, userEvent, 'More options for The Salt Cartographer')
    await clickRole(b, userEvent, 'menuitem', 'Not reading this one')
    await seeText(b, /It won't be suggested here again\./)
    await waitFor(() => expect(b.queryByRole('button', { name: /View and add The Salt Cartographer/ })).toBeNull())
    await seeText(b, '8 titles')
  },
}
export const LibraryOnly: Story = { args: { items: animeResumeItems.filter((i) => i.seriesId != null) } }
export const ExpandedModal: Story = {
  render: renderModal,
  play: async ({ canvasElement }) => { const b = bodyOf(canvasElement); await seeText(b, '9 titles'); await seeRole(b, 'dialog') },
}
export const ExpandedModalLoading: Story = { parameters: { msw: [getHang('/home/from-anime')] }, render: renderModal }
export const ExpandedModalFailed: Story = {
  parameters: { msw: [getFail('/home/from-anime')] }, render: renderModal,
  play: async ({ canvasElement }) => { await seeText(bodyOf(canvasElement), /couldn't load this rail/i) },
}
export const ExpandedModalEmpty: Story = { parameters: { msw: [getJson('/home/from-anime', { items: [], total: 0 })] }, render: renderModal }
