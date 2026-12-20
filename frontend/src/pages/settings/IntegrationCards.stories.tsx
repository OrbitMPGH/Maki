import type { ComponentType } from 'react'
import type { HttpHandler } from 'msw'
import { settingsMsw } from '@sb/mocks/settings'
import { getFail, getJson } from '@sb/mocks/api'
import { importListsSettings, scrobbleSettings } from '@sb/mocks/settings/data'
import { bodyOf, clickBtn, expect, goneText, isChecked, noRole, roleVal, seeText, textPlay, wf, withMaxWidth, type Meta, type StoryObj } from '@sb/storyHelpers'
import { ImportListSettingsSection, KavitaCard, ScrobbleSection } from './IntegrationCards'

const meta = { component: ScrobbleSection, tags: ['ai-generated'], parameters: { layout: 'padded', msw: settingsMsw() }, decorators: [withMaxWidth(860)] } satisfies Meta<typeof ScrobbleSection>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const make = (Comp?: ComponentType) => (fn: (ctx: PlayCtx) => Promise<unknown>, ...h: HttpHandler[]): Story => ({
  ...(Comp ? { render: () => <Comp /> } : {}), ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}), play: async (ctx) => { await fn(ctx) },
})
const scrobble = make()
export const TrackersAdmin = scrobble(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, /^AniList/)
  const clientId = await canvas.findAllByRole('textbox', { name: 'Client ID' })
  await wf(() => expect(clientId[0]).toHaveValue('48211'))
  await roleVal(canvas, 'textbox', 'Sync interval (minutes)', '30')
})
export const TrackersSecretSaved = scrobble(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, /^AniList/)
  const [anilistSecret] = await canvas.findAllByLabelText('Client secret')
  await expect(anilistSecret).toHaveValue('')
  await expect(anilistSecret).toHaveAttribute('placeholder', 'Saved')
  await userEvent.type(anilistSecret, 'x')
  await seeText(canvas, 'Unsaved')
  await userEvent.clear(anilistSecret)
  await goneText(canvas, 'Unsaved')
  await clickBtn(canvas, userEvent, /^MyAnimeList/)
  await wf(() => expect(canvas.getAllByLabelText('Client secret').some((f) => !f.hasAttribute('placeholder'))).toBe(true))
})
export const TrackersReader: Story = {
  parameters: { auth: 'reader', msw: settingsMsw(getJson('/settings/scrobble', { ...scrobbleSettings, isAdmin: false })) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByLabelText('Personal Access Token')).toBeInTheDocument()
    await noRole(canvas, 'textbox', 'Client ID')
    await noRole(canvas, 'textbox', 'Sync interval (minutes)')
  },
}
export const TrackersEditShowsSave = scrobble(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, /^Kitsu/)
  const email = await canvas.findByRole('textbox', { name: 'Email' })
  await wf(() => expect(email).toHaveValue('rin@example.test'))
  await userEvent.type(email, '.au')
  await seeText(canvas, 'Unsaved')
})
export const TrackersPlanToRead = scrobble(
  ({ canvas }) => isChecked(canvas, 'switch', /^Add unread series as plan-to-read/),
  getJson('/settings/scrobble', { ...scrobbleSettings, planToRead: true }),
)
const kavita = make(KavitaCard)
export const KavitaConnected = kavita(async ({ canvas }) => {
  await roleVal(canvas, 'textbox', 'URL', 'http://192.168.1.20:5000')
  await roleVal(canvas, 'textbox', 'Path as Maki sees it', '/library')
  await wf(() => expect(canvas.getByLabelText("Attribute Kavita's reading to")).toHaveValue('Maki'))
})
export const KavitaLibraryFilter = kavita(textPlay('Manga'))
export const KavitaNotSetUp = kavita(
  textPlay('Set up the Kavita connection above to pick libraries.'),
  getJson('/settings/kavita', { url: null, apiKey: null, pathMapFrom: null, pathMapTo: null, userId: null }),
)
export const KavitaLibrariesUnavailable = kavita(
  textPlay(/Could not load libraries from Kavita/),
  getFail('/settings/kavita/libraries', 502, 'Kavita did not answer.'),
)
export const KavitaTestConnection = kavita(async ({ canvas, userEvent }) => {
  await roleVal(canvas, 'textbox', 'URL', 'http://192.168.1.20:5000')
  await clickBtn(canvas, userEvent, 'Test')
  await seeText(bodyOf(), 'Kavita is reachable')
})
const imports = make(ImportListSettingsSection)
export const ImportListsAdmin = imports(async ({ canvas }) => {
  await expect(await canvas.findByRole('switch', { name: 'Enable import lists for everyone' })).toBeInTheDocument()
  await seeText(canvas, /could not be matched and (was|were) not added/)
})
export const ImportListsReader: Story = {
  ...imports(async ({ canvas }) => {
    await seeText(canvas, /could not be matched and (was|were) not added/)
    await noRole(canvas, 'switch', 'Enable import lists for everyone')
  }),
  parameters: { auth: 'reader' },
}
export const ImportListsDisabledInstanceWide = imports(
  ({ canvas }) => isChecked(canvas, 'switch', 'Enable import lists for everyone', false),
  getJson('/settings/importlists', { ...importListsSettings, enabled: false }),
)
