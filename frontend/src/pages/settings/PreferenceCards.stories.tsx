import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith } from '../../../.storybook/mocks/api'
import { expectSavedAtOnce, recordServer } from '../../../.storybook/mocks/record'
import { uiSettings } from '../../../.storybook/mocks/shared'
import { toastsSaying } from '../../../.storybook/mocks/toasts'
import type { DiscoverSettings, UiSettings } from '../../api/hooks'
import {
  AppearanceSection,
  DiscoverSection,
  HomeSectionsSection,
  LanguageSection,
  SeriesCardsSection,
  SeriesPageSection,
  TitleLanguageSection,
} from './PreferenceCards'

/** Nothing here is a default, so a save that drops a field shows. */
const ui = recordServer<UiSettings>('/settings/ui', {
  ...uiSettings,
  startPage: 'discover',
  homeLayout: { ...uiSettings.homeLayout, sections: [...uiSettings.homeLayout.sections].reverse() },
  seriesSections: { related: false, similar: true },
  titleLanguage: 'ja,en',
  language: 'de',
  cardProgress: 'downloads',
})
const discover = recordServer<DiscoverSettings>('/settings/discover', { maxContentRating: 'safe' })

const onRecord = {
  parameters: { msw: settingsMsw(...ui.handlers, ...discover.handlers) },
  beforeEach: () => {
    ui.reset()
    discover.reset()
  },
}

const pick = async ({ canvas, userEvent }: Pick<Parameters<NonNullable<Story['play']>>[0], 'canvas' | 'userEvent'>, field: string, option: string) => {
  const input = await canvas.findByRole('combobox', { name: field })
  await waitFor(() => expect(input).toBeEnabled())
  await userEvent.click(input)
  await userEvent.click(await within(document.body).findByRole('option', { name: option }))
}

// One file for the group: the meta's component is the first card and the other stories render their
// own through `render`.
const meta = {
  component: DiscoverSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 820 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof DiscoverSection>

export default meta
type Story = StoryObj<typeof meta>

export const ContentRating: Story = {
  play: async ({ canvas, userEvent }) => {
    const suggestive = await canvas.findByRole('button', { name: /^Suggestive/ })
    await waitFor(() => expect(suggestive).toHaveAttribute('aria-pressed', 'true'))
    await userEvent.click(await canvas.findByRole('button', { name: /^Erotica/ }))
  },
}

export const ContentRatingSavesAtOnce: Story = {
  ...onRecord,
  play: async ({ canvas, userEvent }) => {
    const safe = await canvas.findByRole('button', { name: /^Safe/ })
    await waitFor(() => expect(safe).toHaveAttribute('aria-pressed', 'true'))
    await expectSavedAtOnce(
      { canvas, userEvent },
      discover,
      () => userEvent.click(canvas.getByRole('button', { name: /^Suggestive/ })),
      { maxContentRating: 'suggestive' },
    )
    await waitFor(() => expect(safe).toHaveAttribute('aria-pressed', 'true'))
    await waitFor(() => expect(safe).toHaveFocus())
  },
}

export const ContentRatingLoadFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/settings/discover'), () => failWith(500))) },
  play: async ({ canvas }) => {
    // Falls back to the server default while the setting cannot be read.
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Erotica/ })).toHaveAttribute('aria-pressed', 'true'))
  },
}

export const Language: Story = {
  render: () => <LanguageSection />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByLabelText('Interface language')).toBeInTheDocument()
    await expect(await canvas.findByText(/machine-made/)).toBeVisible()
  },
}

/** English is what the story already runs in, so nothing around it changes language. */
export const LanguageSavesAtOnce: Story = {
  ...onRecord,
  render: () => <LanguageSection />,
  play: async ({ canvas, userEvent }) => {
    await pick({ canvas, userEvent }, 'Interface language', 'English')
    await waitFor(() => expect(ui.sent).toEqual([{ ...ui.stored(), language: 'en' }]))
    await expect(ui.sent[0].titleLanguage).toBe('ja,en')
    await expect(await canvas.findByRole('button', { name: 'Undo' })).toBeVisible()
  },
}

export const TitleLanguageSavesAtOnce: Story = {
  ...onRecord,
  render: () => <TitleLanguageSection />,
  play: async ({ canvas, userEvent }) => {
    await expectSavedAtOnce(
      { canvas, userEvent },
      ui,
      () => pick({ canvas, userEvent }, 'Title language', 'Korean'),
      { titleLanguage: 'ko,en' },
    )
  },
}

export const SeriesCards: Story = {
  ...onRecord,
  render: () => <SeriesCardsSection />,
  play: async ({ canvas, userEvent }) => {
    const group = within(await canvas.findByRole('radiogroup', { name: 'Reading progress' }))
    await waitFor(() => expect(group.getByRole('radio', { name: 'Ring' })).toBeChecked())
    await expectSavedAtOnce(
      { canvas, userEvent },
      ui,
      () => userEvent.click(group.getByRole('radio', { name: 'Bar' })),
      { cardProgress: 'reading' },
    )
  },
}

export const TitleLanguage: Story = {
  render: () => <TitleLanguageSection />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/ui'), () => HttpResponse.json({ ...uiSettings, titleLanguage: 'ja,en' }))),
  },
  play: async ({ canvas }) => {
    const select = await canvas.findByLabelText('Title language', { selector: 'input' })
    await waitFor(() => expect(select).toHaveValue('Japanese'))
  },
}

export const SeriesPage: Story = {
  render: () => <SeriesPageSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/ui'), () => HttpResponse.json({ ...uiSettings, seriesSections: { related: true, similar: false } })),
    ),
  },
  play: async ({ canvas }) => {
    const similar = await canvas.findByRole('switch', { name: /^More like this/ })
    await waitFor(() => expect(similar).not.toBeChecked())
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Related series/ })).toBeChecked())
  },
}

export const SeriesPageSavesAtOnce: Story = {
  ...onRecord,
  render: () => <SeriesPageSection />,
  play: async ({ canvas, userEvent }) => {
    const related = await canvas.findByRole('switch', { name: 'Related series' })
    await waitFor(() => expect(related).toBeEnabled())
    await expectSavedAtOnce({ canvas, userEvent }, ui, () => userEvent.click(related), {
      seriesSections: { related: true, similar: true },
    })
  },
}

export const SeriesPageNotSaved: Story = {
  ...onRecord,
  render: () => <SeriesPageSection />,
  play: async ({ canvas, userEvent }) => {
    const related = await canvas.findByRole('switch', { name: 'Related series' })
    await waitFor(() => expect(related).toBeEnabled())
    ui.fail()
    await userEvent.click(related)
    await expect(await canvas.findByText('Not saved. The disk is full')).toBeVisible()
    await expect(toastsSaying('The disk is full')).toHaveLength(0)
    await expect(related).not.toBeChecked()
    await userEvent.click(canvas.getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(ui.stored().seriesSections).toEqual({ related: true, similar: true }))
    await expect(related).toBeChecked()
  },
}

export const HomeSavesAtOnce: Story = {
  ...onRecord,
  render: () => <HomeSectionsSection />,
  play: async ({ canvas, userEvent }) => {
    const group = within(await canvas.findByRole('radiogroup', { name: 'Start page' }))
    await waitFor(() => expect(group.getByRole('radio', { name: 'Discover' })).toBeChecked())
    await expectSavedAtOnce(
      { canvas, userEvent },
      ui,
      () => userEvent.click(group.getByRole('radio', { name: 'Library' })),
      { startPage: 'library' },
    )
  },
}

/** Without Home the server moves the start page to Library. Undo brings both back. */
const homeFirst = recordServer<UiSettings>('/settings/ui', { ...uiSettings, titleLanguage: 'ja,en' }, (body) => ({
  ...body,
  startPage: !body.homeLayout.enabled && body.startPage === 'home' ? 'library' : body.startPage,
}))

export const HomeOffAndBack: Story = {
  render: () => <HomeSectionsSection />,
  parameters: { msw: settingsMsw(...homeFirst.handlers) },
  beforeEach: homeFirst.reset,
  play: async ({ canvas, userEvent }) => {
    const toggle = await canvas.findByRole('switch', { name: 'Show the Home page' })
    await waitFor(() => expect(toggle).toBeEnabled())
    await userEvent.click(toggle)
    await waitFor(() => expect(homeFirst.stored().startPage).toBe('library'))
    await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(homeFirst.stored().startPage).toBe('home'))
    await expect(homeFirst.stored().homeLayout.enabled).toBe(true)
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Home' })).toBeChecked())
  },
}

/** A start page chosen while Home is off is newer than the one Undo remembers. */
export const HomeBackKeepsANewStartPage: Story = {
  render: () => <HomeSectionsSection />,
  parameters: { msw: settingsMsw(...homeFirst.handlers) },
  beforeEach: homeFirst.reset,
  play: async ({ canvas, userEvent }) => {
    const toggle = await canvas.findByRole('switch', { name: 'Show the Home page' })
    await waitFor(() => expect(toggle).toBeEnabled())
    await userEvent.click(toggle)
    await waitFor(() => expect(homeFirst.stored().startPage).toBe('library'))
    const undo = await canvas.findByRole('button', { name: 'Undo' })
    await userEvent.hover(undo)
    await userEvent.click(canvas.getByRole('radio', { name: 'Discover' }))
    await waitFor(() => expect(homeFirst.stored().startPage).toBe('discover'))
    await userEvent.click(canvas.getAllByRole('button', { name: 'Undo' }).at(-1)!)
    await waitFor(() => expect(homeFirst.stored().homeLayout.enabled).toBe(true))
    await expect(homeFirst.stored().startPage).toBe('discover')
  },
}

export const HomeAndStartPage: Story = {
  render: () => <HomeSectionsSection />,
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('link', { name: /Edit Home layout/ })).toHaveAttribute('href', '/home?edit=1'))
    await waitFor(() => expect(canvas.getByRole('link', { name: /Edit Discover layout/ })).toHaveAttribute('href', '/discover?edit=1'))
    const startPage = await canvas.findByRole('radiogroup', { name: 'Start page' })
    await waitFor(() => expect(within(startPage).getByRole('radio', { name: 'Home' })).toBeChecked())
  },
}

export const HomeTurnedOff: Story = {
  render: () => <HomeSectionsSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/ui'), () =>
        HttpResponse.json({ ...uiSettings, startPage: 'library', homeLayout: { ...uiSettings.homeLayout, enabled: false } }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    const toggle = await canvas.findByRole('switch', { name: /^Show the Home page/ })
    await waitFor(() => expect(toggle).not.toBeChecked())
    await waitFor(() => expect(canvas.getByRole('link', { name: /Edit Home layout/ })).toHaveAttribute('data-disabled', 'true'))
  },
}

export const HomeWithoutLocalDatabase: Story = {
  render: () => <HomeSectionsSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/metadata'), () =>
        HttpResponse.json({ dumpPresent: false, dumpSizeBytes: null, dumpRefreshedAt: null, dumpDownloadFailed: false }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: /Edit Home layout/ })).toBeVisible()
    await waitFor(() => expect(canvas.queryByRole('link', { name: /Edit Discover layout/ })).toBeNull())
  },
}

export const ReduceMotion: Story = {
  render: () => <AppearanceSection />,
  play: async ({ canvas, userEvent }) => {
    const group = within(await canvas.findByRole('radiogroup', { name: 'Reduce motion' }))
    await userEvent.click(group.getByRole('radio', { name: 'Always' }))
    await waitFor(() => expect(document.documentElement.dataset.reduceMotion).toBe(''))
    await waitFor(() => expect(canvas.getByRole('switch', { name: 'Page transitions' })).toBeDisabled())
    await expect(canvas.getAllByText('Off while motion is reduced.')).toHaveLength(3)
    await userEvent.click(canvas.getByRole('button', { name: /^Reset Reduce motion/ }))
    await waitFor(() => expect(group.getByRole('radio', { name: 'Match system' })).toBeChecked())
    // The browser running this may ask for reduced motion itself, which gives the rows another reason.
    await waitFor(() => expect(canvas.queryByText('Off while motion is reduced.')).toBeNull())
  },
}

export const Appearance: Story = {
  render: () => <AppearanceSection />,
  play: async ({ canvas, userEvent }) => {
    const group = within(await canvas.findByRole('radiogroup', { name: 'Background' }))
    const light = await group.findByRole('radio', { name: 'Light' })
    await userEvent.click(light)
    await waitFor(() => expect(light).toHaveAttribute('aria-checked', 'true'))
  },
}
