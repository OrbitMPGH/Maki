import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http, HttpResponse, type HttpHandler } from 'msw'
import { api, failApi, getFail, getHang, getJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { pastTheClaimWindow, toastsSaying } from '../../../.storybook/mocks/toasts'
import { calledWith, clickBtn, dialogOf, noText, seeRole, seeText, type Scope } from '../../../.storybook/storyHelpers'
import { DeclinedReleasesModal } from './DeclinedReleasesModal'

const meta = {
  component: DeclinedReleasesModal,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn() },
  parameters: { msw: settingsMsw() },
} satisfies Meta<typeof DeclinedReleasesModal>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const story = (run: (m: Scope, ctx: PlayCtx) => Promise<void>, ...h: HttpHandler[]): Story => ({
  ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}),
  play: async (ctx) => run(await dialogOf('Declined releases', ctx.canvasElement), ctx),
})
const onUnblock = fn()

export const Default: Story = {
  ...story(async (m, { userEvent }) => {
    await seeText(m, 'The Ninth Kitchen v14 (2024) (Digital) (Saltcellar)')
    await expect(m.getByRole('link', { name: 'The Ninth Kitchen' })).toHaveAttribute('href', '/series/2')
    await clickBtn(m, userEvent, 'Allow The Ninth Kitchen v14 (2024) (Digital) (Saltcellar) again')
    await calledWith(onUnblock, 42)
  }, http.post(api('/upgrades/proposals/:id/unblock'), ({ params }) => { onUnblock(Number(params.id)); return new HttpResponse(null, { status: 204 }) })),
  beforeEach: () => onUnblock.mockClear(),
}
export const Empty = story(async (m) => { await seeText(m, 'No declined releases') }, getJson('/upgrades/proposals', []))
export const Loading = story(async (m, { canvasElement }) => {
  await waitFor(() => expect(canvasElement.ownerDocument.querySelector('[role="dialog"] [aria-busy]')).not.toBeNull())
  await noText(m, 'No declined releases')
}, getHang('/upgrades/proposals'))
export const LoadFailed = story(async (m) => {
  await seeText(m, "Couldn't load declined releases")
  await seeRole(m, 'button', 'Retry')
}, getFail('/upgrades/proposals'))
export const UnblockRefused = story(async (m, { userEvent }) => {
  await clickBtn(m, userEvent, /^Allow Lanterns Over Kasumi/)
  await seeText(m, 'That proposal was already resolved.')
  await pastTheClaimWindow()
  await expect(toastsSaying('That proposal was already resolved.')).toHaveLength(0)
}, failApi('post', '/upgrades/proposals/:id/unblock', 409, 'That proposal was already resolved.'))
