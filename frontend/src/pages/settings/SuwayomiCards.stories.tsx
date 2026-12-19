import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { failApi, getJson, hoursAgo } from '../../../.storybook/mocks/api'
import { sources, suwayomiConnection } from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, clickBtn, clickRole, isDisabled, isEnabled, noRole, seeRole, seeText, textPlay, withMaxWidth, type Scope,
} from '../../../.storybook/storyHelpers'
import { SuwayomiCard } from './SuwayomiCards'

const meta = {
  component: SuwayomiCard,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(860)],
} satisfies Meta<typeof SuwayomiCard>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const story = (play: (ctx: PlayCtx) => Promise<unknown>, ...h: HttpHandler[]): Story => ({
  ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}),
  play: async (ctx) => { await play(ctx) },
})
const noSuwayomi = () => getJson('/search/sources', sources.filter((s) => s.provider !== 'suwayomi'))
async function waitUrl(c: Scope) {
  const url = await c.findByRole('textbox', { name: 'URL' })
  await waitFor(() => expect(url).toHaveValue('http://suwayomi:4567'))
  return url
}

export const Connected = story(async ({ canvas }) => {
  await waitUrl(canvas)
  await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Username' })).toHaveValue('maki'))
  await seeText(canvas, '3 Suwayomi sources, 1 switched on.')
  await isEnabled(canvas, 'button', 'Manage sources')
  await waitFor(() => expect(canvas.getByRole('status')).toHaveTextContent('Connected'))
})
export const LastTestFailed = story(async ({ canvas }) => {
  const line = await canvas.findByRole('status')
  await waitFor(() => expect(line).toHaveTextContent('Failing'))
  await seeText(canvas, 'Suwayomi refused the username or password.')
}, getJson('/settings/connection-tests', [{ key: 'suwayomi', ok: false, message: 'Suwayomi refused the username or password.', testedAt: hoursAgo(3) }]))
export const NotConnected = story(async ({ canvas }) => {
  await waitFor(() => expect(canvas.getByRole('status')).toHaveTextContent('Not set up'))
  await isDisabled(canvas, 'button', 'Test')
  await isDisabled(canvas, 'button', 'Manage sources')
  await noRole(canvas, 'textbox', 'Username')
}, getJson('/settings/suwayomi', { url: null, authMode: 'none', username: null, passwordSet: false }), noSuwayomi())
export const ConnectedWithoutSources = story(textPlay('No Suwayomi sources yet.'), noSuwayomi())
export const AuthModeShowsCredentials = story(async ({ canvas, userEvent }) => {
  await waitUrl(canvas)
  await clickRole(canvas, userEvent, 'radio', 'Basic auth')
  await seeRole(canvas, 'textbox', 'Username')
  await seeText(canvas, 'Unsaved')
}, getJson('/settings/suwayomi', { ...suwayomiConnection, authMode: 'none', username: null, passwordSet: false }))
export const TestConnection = story(async ({ canvas, userEvent }) => {
  await waitUrl(canvas)
  await clickBtn(canvas, userEvent, 'Test')
  await seeText(bodyOf(), 'Suwayomi v2.1.1 answered with 12 sources installed.')
})
export const TestConnectionFails = story(async ({ canvas, userEvent }) => {
  await waitUrl(canvas)
  await clickBtn(canvas, userEvent, 'Test')
  await isEnabled(canvas, 'button', 'Test')
}, failApi('post', '/settings/suwayomi/test', 502, 'Suwayomi did not answer.'))
export const ChangingTheUrlWarnsAboutThePassword = story(async ({ canvas, userEvent }) => {
  await userEvent.type(await waitUrl(canvas), '/suwayomi')
  await seeText(canvas, 'A new URL clears the saved password, so enter it again.')
  await isDisabled(canvas, 'button', 'Manage sources')
})
export const ManageSourcesOpensModal = story(async ({ canvas, canvasElement, userEvent }) => {
  await isEnabled(canvas, 'button', 'Manage sources')
  await clickBtn(canvas, userEvent, 'Manage sources')
  const dlg = await bodyOf(canvasElement).findByRole('dialog')
  await waitFor(() => expect(dlg).toBeVisible())
  await seeText(within(dlg), 'Multi Archive')
})
