import type { ComponentType } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { getFail, getJson } from '../../../.storybook/mocks/api'
import { uiSettings } from '../../../.storybook/mocks/shared'
import { clickBtn, isChecked, isDisabled, noText, seeRole, seeText, withMaxWidth } from '../../../.storybook/storyHelpers'
import {
  AppearanceSection, DiscoverSection, HomeSectionsSection, LanguageSection, SeriesPageSection, TitleLanguageSection,
} from './PreferenceCards'

const meta = {
  component: DiscoverSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(820)],
} satisfies Meta<typeof DiscoverSection>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const make = (Comp?: ComponentType) => (fn: (ctx: PlayCtx) => Promise<unknown>, ...h: HttpHandler[]): Story => ({
  ...(Comp ? { render: () => <Comp /> } : {}),
  ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}),
  play: async (ctx) => { await fn(ctx) },
})
const uiPatch = (patch: Partial<typeof uiSettings>) => getJson('/settings/ui', { ...uiSettings, ...patch })

const discover = make()
export const ContentRating = discover(async ({ canvas, userEvent }) => {
  const suggestive = await canvas.findByRole('button', { name: /^Suggestive/ })
  await waitFor(() => expect(suggestive).toHaveAttribute('aria-pressed', 'true'))
  await clickBtn(canvas, userEvent, /^Erotica/)
})
export const ContentRatingLoadFailed = discover(
  ({ canvas }) => waitFor(() => expect(canvas.getByRole('button', { name: /^Erotica/ })).toHaveAttribute('aria-pressed', 'true')),
  getFail('/settings/discover'),
)
export const Language = make(LanguageSection)(async ({ canvas }) => {
  await expect(await canvas.findByLabelText('Interface language')).toBeInTheDocument()
  await seeText(canvas, /machine-made/)
})
export const TitleLanguage = make(TitleLanguageSection)(async ({ canvas }) => {
  const select = await canvas.findByLabelText('Title language', { selector: 'input' })
  await waitFor(() => expect(select).toHaveValue('Japanese'))
}, uiPatch({ titleLanguage: 'ja,en' }))
export const SeriesPage = make(SeriesPageSection)(async ({ canvas }) => {
  await isChecked(canvas, 'switch', /^More like this/, false)
  await isChecked(canvas, 'switch', /^Related series/)
}, uiPatch({ seriesSections: { related: true, similar: false } }))

const home = make(HomeSectionsSection)
export const HomeAndStartPage = home(async ({ canvas }) => {
  await waitFor(() => expect(canvas.getByRole('link', { name: /Edit Home layout/ })).toHaveAttribute('href', '/home?edit=1'))
  await waitFor(() => expect(canvas.getByRole('link', { name: /Edit Discover layout/ })).toHaveAttribute('href', '/discover?edit=1'))
  await isChecked(within(await canvas.findByRole('radiogroup', { name: 'Start page' })), 'radio', 'Home')
})
export const HomeTurnedOff = home(async ({ canvas }) => {
  await isChecked(canvas, 'switch', /^Show the Home page/, false)
  await waitFor(() => expect(canvas.getByRole('link', { name: /Edit Home layout/ })).toHaveAttribute('data-disabled', 'true'))
}, uiPatch({ startPage: 'library', homeLayout: { ...uiSettings.homeLayout, enabled: false } }))
export const HomeWithoutLocalDatabase = home(async ({ canvas }) => {
  await seeRole(canvas, 'link', /Edit Home layout/)
  await waitFor(() => expect(canvas.queryByRole('link', { name: /Edit Discover layout/ })).toBeNull())
}, getJson('/settings/metadata', { dumpPresent: false, dumpSizeBytes: null, dumpRefreshedAt: null, dumpDownloadFailed: false }))

const appearance = make(AppearanceSection)
export const ReduceMotion = appearance(async ({ canvas, userEvent }) => {
  await userEvent.click(within(await canvas.findByRole('radiogroup', { name: 'Reduce motion' })).getByRole('radio', { name: 'Always' }))
  await waitFor(() => expect(document.documentElement.dataset.reduceMotion).toBe(''))
  await isDisabled(canvas, 'switch', 'Page transitions')
  await noText(canvas, /Your device asks for reduced motion/)
})
export const Appearance = appearance(async ({ canvas, userEvent }) => {
  const light = await within(await canvas.findByRole('radiogroup', { name: 'Background' })).findByRole('radio', { name: 'Light' })
  await userEvent.click(light)
  await waitFor(() => expect(light).toHaveAttribute('aria-checked', 'true'))
})
