import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { getFail, getHang, getJson } from '../../.storybook/mocks/api'
import { homePage, homeUi, progressSummary } from '../../.storybook/mocks/home'
import { metadataSettings } from '../../.storybook/mocks/shared'
import { bodyOf, clickBtn, noRole, noText, rolePlay, route, seeRole, seeText, textPlay, type Scope, type TextMatch } from '../../.storybook/storyHelpers'
import HomePage from './HomePage'

const meta = {
  component: HomePage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...route('/'), msw: homePage() },
} satisfies Meta<typeof HomePage>

export default meta
type Story = StoryObj<typeof meta>

const msw = (...h: Parameters<typeof homePage>) => ({ msw: homePage(...h) })
const layout = (options: Parameters<typeof homeUi>[0]) => getJson('/settings/ui', homeUi(options))
const h2 = (canvas: Scope, name: TextMatch) => canvas.findByRole('heading', { level: 2, name })
const seeH2 = async (canvas: Scope, ...names: TextMatch[]) => { for (const n of names) await expect(await h2(canvas, n)).toBeVisible() }
const noGlanceAfter = (heading: TextMatch, handlers: Parameters<typeof homePage>): Story => ({
  parameters: msw(...handlers),
  play: async ({ canvas }) => { await seeH2(canvas, heading); await noRole(canvas, 'region', 'Last 5 weeks') },
})

export const Default: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, 'Continue reading')
    await seeH2(canvas, /recently added/i, /you might like/i, /currently popular/i)
  },
}

export const SeparationBreak: Story = {
  args: { separation: 'break' },
  play: async ({ canvas }) => {
    const zone = await canvas.findByRole('region', { name: 'Not in your library yet' })
    const picks = await h2(canvas, /you might like/i)
    await waitFor(() => expect(zone).toContainElement(picks))
    await expect(zone).not.toContainElement(await h2(canvas, /recently added/i))
  },
}

export const SeparationWell: Story = {
  args: { separation: 'well' },
  play: async ({ canvas }) => {
    const zone = await canvas.findByRole('region', { name: 'Not in your library yet' })
    const popular = await h2(canvas, /currently popular/i)
    await waitFor(() => expect(zone).toContainElement(popular))
  },
}

export const SeparationTagged: Story = {
  args: { separation: 'tagged' },
  play: async ({ canvas }) => {
    await h2(canvas, /currently popular/i)
    await waitFor(() => expect(canvas.getAllByText('Not in your library').length).toBeGreaterThanOrEqual(3))
    await noRole(canvas, 'region', 'Not in your library yet')
  },
}

export const CustomRails: Story = {
  parameters: msw(layout({ rails: [1, 2, 3] })),
  play: async ({ canvas }) => { await seeH2(canvas, 'Unread favourites', 'Cozy picks', 'Top rated romance') },
}

export const GlanceRidesTheHero: Story = {
  play: async ({ canvas, canvasElement }) => {
    const glance = await canvas.findByRole('region', { name: 'Last 5 weeks' })
    await waitFor(() => expect(glance).toHaveAttribute('data-hosted'))
    await expect(canvasElement.querySelector('.continue-section')).toContainElement(glance)
  },
}

export const NextUpBesideTheHero: Story = {
  parameters: msw(layout({ options: { continue: { nextUpBeside: true } } })),
  play: async ({ canvas, canvasElement }) => {
    await expect(canvasElement.querySelector('.continue-lead')).toContainElement(await canvas.findByRole('region', { name: 'Next up' }))
    await expect(canvasElement.querySelector('.continue-section')).toContainElement(await canvas.findByRole('region', { name: 'Last 5 weeks' }))
    await expect(canvasElement.querySelector('.continue-tray')).toBeNull()
  },
}

export const GlanceGoneWithContinueOff: Story = noGlanceAfter(/recently added/i, [layout({ off: ['continue'], options: { continue: { glance: true } } })])
export const GlanceHiddenUntilFirstDayRead: Story = noGlanceAfter('Lanterns Over Kasumi', [getJson('/progress/heatmap', [])])
export const GlanceSwitchedOff: Story = noGlanceAfter('Lanterns Over Kasumi', [layout({ options: { continue: { glance: false } } })])
export const ProgressionSwitchedOff: Story = noGlanceAfter('Lanterns Over Kasumi', [getJson('/progress/summary', { ...progressSummary, enabled: false })])

export const GlanceWithoutAHero: Story = {
  parameters: msw(layout({ hero: { continue: false } })),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('region', { name: 'Last 5 weeks' })).not.toHaveAttribute('data-hosted')
    await seeH2(canvas, /continue reading/i)
  },
}

export const GlanceWithStreaksOff: Story = {
  parameters: msw(getJson('/progress/summary', { ...progressSummary, showStreaks: false })),
  play: async ({ canvas }) => {
    const glance = within(await canvas.findByRole('region', { name: 'Last 5 weeks' }))
    await expect(glance.getByText('Days read')).toBeVisible()
    await expect(glance.queryByLabelText(/Current streak/)).toBeNull()
  },
}

export const NoReadTracking: Story = {
  parameters: msw(getJson('/reader/used', { used: false }), getJson('/home/reading', { continueReading: [] })),
  play: async ({ canvas }) => {
    await seeText(canvas, /connect kavita/i)
    await noRole(canvas, 'region', 'Last 5 weeks')
  },
}

export const NothingToPickUp: Story = {
  parameters: msw(getJson('/home/reading', { continueReading: [] })),
  play: async ({ canvas }) => {
    await seeText(canvas, 'Nothing to pick up yet')
    await waitFor(() => expect(canvas.getByRole('link', { name: /browse library/i })).toHaveAttribute('href', '/library'))
  },
}

export const ReadingFailed: Story = {
  parameters: msw(getFail('/home/reading')),
  play: async ({ canvas }) => {
    await seeText(canvas, /couldn't load your reading progress/i)
    await seeRole(canvas, 'button', 'Retry')
  },
}

export const SectionsLoading: Story = { parameters: msw(getHang('/home/reading'), getHang('/home/recently-added'), getHang('/home/from-anime')) }
export const SettingsLoading: Story = { parameters: msw(getHang('/settings/ui')) }
export const LibraryFailed: Story = { parameters: msw(getFail('/series')), play: textPlay(/couldn't load your library/i) }
export const LibraryFailedHasRetry: Story = { parameters: msw(getFail('/series')), play: rolePlay('button', 'Retry') }
export const EverySectionOff: Story = {
  parameters: msw(layout({ off: ['continue', 'recent', 'weekly', 'recommended', 'fromanime', 'following', 'popular'] })),
  play: textPlay('Every section is switched off'),
}
export const AsReader: Story = { parameters: { auth: 'reader' }, play: textPlay('Continue reading') }
export const EditLayoutLoadFailed: Story = { parameters: { ...route('/?edit=1'), ...msw(getFail('/rails')) }, play: textPlay('The layout could not be loaded.') }

export const EmptyLibrary: Story = {
  parameters: msw(getJson('/series', [])),
  play: async ({ canvas }) => {
    await seeText(canvas, 'Nothing in your library yet')
    await waitFor(() => expect(canvas.getByRole('link', { name: 'Add series' })).toHaveAttribute('href', '/add'))
    await waitFor(() => expect(canvas.getByRole('link', { name: /import a folder/i })).toHaveAttribute('href', '/import'))
  },
}

export const EmptyLibraryAsReader: Story = {
  parameters: { auth: 'reader', ...msw(getJson('/series', [])) },
  play: async ({ canvas }) => {
    await seeRole(canvas, 'link', 'Request series')
    await noRole(canvas, 'link', /import a folder/i)
  },
}

export const OfflineWithoutLibrary: Story = {
  parameters: msw(getFail('/series', 503, 'Not available offline', 'offline.unavailable')),
  play: async ({ canvas }) => {
    await seeH2(canvas, "You're offline")
    await noText(canvas, /couldn't load your library/i)
  },
}

export const LayoutFailed: Story = {
  parameters: msw(getFail('/settings/ui')),
  play: async ({ canvas }) => {
    await seeText(canvas, /Couldn't load your Home layout/)
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
    await noText(canvas, 'Nothing to pick up yet')
  },
}

export const WithoutLocalDatabase: Story = {
  parameters: msw(layout({ rails: [1, 2, 3] }), getJson('/settings/metadata', { ...metadataSettings, dumpPresent: false })),
  play: async ({ canvas }) => {
    await seeH2(canvas, 'Unread favourites')
    await expect(canvas.queryByRole('heading', { level: 2, name: /currently popular/i })).toBeNull()
    await expect(canvas.queryByRole('heading', { level: 2, name: 'Cozy picks' })).toBeNull()
  },
}

export const EditLayout: Story = {
  parameters: { ...route('/?edit=1'), ...msw(layout({ rails: [1, 2] })) },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Editing layout')
    await seeRole(canvas, 'button', 'Done')
  },
}

export const OpenLayoutEditor: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Edit layout')
    await seeText(canvas, 'Editing layout')
    await clickBtn(canvas, userEvent, 'Cancel')
    await seeText(canvas, 'Continue reading')
  },
}

export const AddRailFromHome: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Add a rail' }))[0])
    await waitFor(async () => expect(await bodyOf(canvasElement).findByRole('dialog', { name: 'New rail' })).toBeVisible())
  },
}
