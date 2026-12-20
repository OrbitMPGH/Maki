import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { failApi, getJson, minutesAgo, postJson } from '../../.storybook/mocks/api'
import { settingsMsw } from '../../.storybook/mocks/settings'
import { bodyOf, clickBtn, isDisabled, isEnabled, noText, rolePlay, seeRole, seeText, textPlay, withMaxWidth } from '../../.storybook/storyHelpers'
import type { ConnectionTestStatus } from '../api/hooks'
import { ConnectionForm, ConnectionSettingsCard } from './ConnectionSettingsCard'

const URL_VAL = 'http://192.168.1.10:8191'
const clientField = { key: 'kind', label: 'Client', options: [{ value: 'qbittorrent', label: 'qBittorrent' }, { value: 'deluge', label: 'Deluge' }] }
const dlBase = { name: 'downloadclient' as const, title: 'Download client', description: 'The torrent client volume releases are sent to.' }
const meta = {
  component: ConnectionSettingsCard, tags: ['ai-generated'], decorators: [withMaxWidth(860)], parameters: { layout: 'padded', msw: settingsMsw() },
  args: { name: 'flaresolverr', title: 'FlareSolverr', description: 'Solves Cloudflare challenges for sources that need it.', fields: [{ key: 'url', label: 'URL', placeholder: 'http://localhost:8191' }] },
} satisfies Meta<typeof ConnectionSettingsCard>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const urlStory = (run: (url: HTMLElement, ctx: PlayCtx) => Promise<void>, msw?: ReturnType<typeof settingsMsw>): Story => ({
  ...(msw ? { parameters: { msw } } : {}),
  play: async (ctx) => { const url = await ctx.canvas.findByRole('textbox', { name: 'URL' }); await waitFor(() => expect(url).toHaveValue(URL_VAL)); await run(url, ctx) },
})
const statusStory = (text: string, results?: ConnectionTestStatus[], extra?: string): Story => ({
  ...(results ? { parameters: { msw: settingsMsw(getJson('/settings/connection-tests', results)) } } : {}),
  play: async ({ canvas }) => { const line = await canvas.findByRole('status'); await waitFor(() => expect(line).toHaveTextContent(text)); if (extra) await seeText(canvas, extra) },
})
export const Saved = urlStory(async (_u, { canvas }) => { await noText(canvas, 'Unsaved') })
export const EditDiscardAndSave = urlStory(async (url, { canvas, userEvent }) => {
  await userEvent.type(url, '/v1')
  await seeText(canvas, 'Unsaved')
  await clickBtn(canvas, userEvent, 'Discard')
  await waitFor(() => expect(url).toHaveValue(URL_VAL))
  await userEvent.type(url, '/v1')
  await clickBtn(canvas, userEvent, 'Save')
  await seeText(bodyOf(), 'Saved')
})
export const TestFails = urlStory(async (_u, { canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Test')
  await isEnabled(canvas, 'button', 'Test')
  await noText(bodyOf(), 'FlareSolverr is reachable')
}, settingsMsw(failApi('post', '/settings/flaresolverr/test', 502, 'Connection refused')))
export const SecretAndSelectFields: Story = {
  args: { ...dlBase, fields: [clientField, { key: 'url', label: 'URL' }, { key: 'password', label: 'Password', secret: true }, { key: 'label', label: 'Label', description: 'Category given to torrents Maki adds.' }] },
  play: async ({ canvas }) => {
    await waitFor(() => { expect(canvas.getByLabelText('Client')).toHaveValue('qBittorrent'); expect(canvas.getByLabelText('Password')).toHaveAttribute('type', 'password') })
  },
}
export const FieldsDependOnValues: Story = {
  args: { ...dlBase, fields: (v) => [clientField, { key: 'url', label: 'URL' }, ...(v.kind === 'deluge' ? [] : [{ key: 'username', label: 'Username' }])] }, play: rolePlay('textbox', 'Username'),
}
export const WithChildren: Story = { args: { children: <p>Extra content a card can render under its fields.</p> }, play: textPlay('Extra content a card can render under its fields.') }
export const BareForm: Story = {
  render: (args) => <ConnectionForm name={args.name} title={args.title} fields={args.fields} />,
  play: async ({ canvas }) => { await seeRole(canvas, 'button', 'Test'); await isDisabled(canvas, 'button', 'Save') },
}
export const StatusConnected = statusStory('Connected', [{ key: 'flaresolverr', ok: true, message: null, testedAt: minutesAgo(4) }])
export const StatusFailed = statusStory('Failing', undefined, 'FlareSolverr did not answer. Check the URL and that it is running.')
export const StatusNotTested = statusStory('Not tested', [])
let testedOnce = false
export const TestUpdatesStatus: Story = {
  beforeEach: () => { testedOnce = false },
  parameters: {
    msw: settingsMsw(
      getJson('/settings/connection-tests', () => (testedOnce ? [{ key: 'flaresolverr', ok: true, message: null, testedAt: new Date().toISOString() }] : [])),
      postJson('/settings/flaresolverr/test', () => { testedOnce = true; return { success: true } }),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    const line = await canvas.findByRole('status')
    await waitFor(() => expect(line).toHaveTextContent('Not tested'))
    await clickBtn(canvas, userEvent, 'Test')
    await waitFor(() => expect(canvas.getByRole('status')).toHaveTextContent('Connected'))
    await seeText(bodyOf(), 'FlareSolverr is reachable')
  },
}
