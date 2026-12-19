import type { ComponentType } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { getFail, getJson } from '../../../.storybook/mocks/api'
import { importListsSettings, scrobbleSettings } from '../../../.storybook/mocks/settings/data'
import { bodyOf, clickBtn, isChecked, noRole, seeText, textPlay, withMaxWidth } from '../../../.storybook/storyHelpers'
import { ImportListSettingsSection, KavitaCard, ScrobbleSection } from './IntegrationCards'

const meta = {
  component: ScrobbleSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(860)],
} satisfies Meta<typeof ScrobbleSection>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const make = (Comp?: ComponentType) => (fn: (ctx: PlayCtx) => Promise<unknown>, ...h: HttpHandler[]): Story => ({
  ...(Comp ? { render: () => <Comp /> } : {}),
  ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}),
  play: async (ctx) => { await fn(ctx) },
})

const scrobble = make()
export const TrackersAdmin = scrobble(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, /^AniList/)
  const clientId = await canvas.findAllByRole('textbox', { name: 'Client ID' })
  await waitFor(() => expect(clientId[0]).toHaveValue('48211'))
  await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Sync interval (minutes)' })).toHaveValue('30'))
})
export const TrackersSecretSaved = scrobble(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, /^AniList/)
  const [anilistSecret] = await canvas.findAllByLabelText('Client secret')
  await expect(anilistSecret).toHaveValue('')
  await expect(anilistSecret).toHaveAttribute('placeholder', 'Saved')
  await userEvent.type(anilistSecret, 'x')
  await seeText(canvas, 'Unsaved')
  await userEvent.clear(anilistSecret)
  await waitFor(() => expect(canvas.queryByText('Unsaved')).toBeNull())
  await clickBtn(canvas, userEvent, /^MyAnimeList/)
  await waitFor(() => expect(canvas.getAllByLabelText('Client secret').some((f) => !f.hasAttribute('placeholder'))).toBe(true))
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
  await waitFor(() => expect(email).toHaveValue('rin@example.test'))
  await userEvent.type(email, '.au')
  await seeText(canvas, 'Unsaved')
})
export const TrackersPlanToRead = scrobble(
  ({ canvas }) => isChecked(canvas, 'switch', /^Add unread series as plan-to-read/),
  getJson('/settings/scrobble', { ...scrobbleSettings, planToRead: true }),
)

const kavita = make(KavitaCard)
export const KavitaConnected = kavita(async ({ canvas }) => {
  await waitFor(() => expect(canvas.getByRole('textbox', { name: 'URL' })).toHaveValue('http://192.168.1.20:5000'))
  await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Path as Maki sees it' })).toHaveValue('/library'))
  await waitFor(() => expect(canvas.getByLabelText("Attribute Kavita's reading to")).toHaveValue('Maki'))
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
  await waitFor(() => expect(canvas.getByRole('textbox', { name: 'URL' })).toHaveValue('http://192.168.1.20:5000'))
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
