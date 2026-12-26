import type { Meta, StoryObj } from '@storybook/react-vite'
import { DirectionProvider } from '@mantine/core'
import { http, HttpResponse } from 'msw'
import { expect, waitFor, within } from 'storybook/test'
import { api } from '../../../../.storybook/mocks/api'
import { settingsMsw } from '../../../../.storybook/mocks/settings'
import { inboxPrefs } from '../../../../.storybook/mocks/settings/data'
import { uiSettings } from '../../../../.storybook/mocks/shared'
import { onPhone } from '../../../../.storybook/phone'
import { setA11yPref } from '../../../lib/a11yPrefs'
import { announceSettingsTarget, forgetSettingsTarget, settingAnchor } from '../../../components/settings/settingsTarget'
import { NewSettingsContext } from '../newSettings'
import { SETTINGS_ENTRIES } from '../registry'
import { Layout } from './PreferencesTabLayout'

const meta = {
  title: 'pages/settings/PreferencesTab',
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div className="settings-content" style={{ display: 'grid', gridTemplateColumns: 'minmax(0, 1fr)', gap: 32, maxWidth: 860 }}>
        <Story />
      </div>
    ),
  ],
  render: () => <Layout />,
} satisfies Meta

export default meta
type Story = StoryObj<typeof meta>

const headings = ['Look', 'Covers and pages', 'Language and content', 'Notifications', 'Accessibility']

/** Five sections, and no card's own heading among them. */
export const Usual: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Events Bell/ })).toBeVisible()
    await expect(canvas.getAllByRole('heading').map((heading) => heading.textContent)).toEqual(headings)
    for (const section of ['Look', 'Accessibility']) {
      await expect(within(canvas.getByRole('region', { name: section })).getByText('This device')).toBeVisible()
    }
    await expect(await canvas.findByRole('button', { name: 'Series page Related series and More like this' })).toBeVisible()
  },
}

/** Every choice away from its default, so each value says something else. */
export const AllSet: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/ui'), () =>
        HttpResponse.json({ ...uiSettings, cardProgress: 'reading', seriesSections: { related: false, similar: true }, titleLanguage: 'ja,en' }),
      ),
      http.get(api('/settings/discover'), () => HttpResponse.json({ maxContentRating: 'pornographic' })),
      http.get(api('/inbox/prefs'), () => HttpResponse.json({ ...inboxPrefs, toasts: false, seriesDefault: 'Reading' })),
      http.get(api('/push/prefs'), () => HttpResponse.json({ types: [] })),
    ),
  },
  beforeEach: () => {
    setA11yPref('reduceMotion', 'always')
    setA11yPref('readableFont', true)
    setA11yPref('contrast', 'on')
    setA11yPref('palette', 'redgreen')
    setA11yPref('largeTargets', true)
    setA11yPref('toastTiming', 'persist')
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Motion.*Reduced$/ })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Series page More like this' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /^Events Bell.*push off$/ })).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^Contrast and colour.*High contrast and Red-green palette$/ })).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^Controls.*Larger controls and Popups stay until dismissed$/ })).toBeVisible()
  },
}

/** Text size grows everything around it; its row stays under the finger, and the closed row says it after. */
export const TextSizeFromItsPage: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('button', { name: /^Events Bell/ })
    await userEvent.click(canvas.getByRole('button', { name: /^Text/ }))
    const sizes = await canvas.findByRole('radiogroup', { name: 'Text size' })
    sizes.scrollIntoView({ block: 'center' })
    const before = sizes.getBoundingClientRect().top
    await userEvent.click(within(sizes).getByRole('radio', { name: '125%' }))
    await waitFor(() => expect(document.documentElement.dataset.textScale).toBe('125'))
    await waitFor(() => expect(Math.abs(sizes.getBoundingClientRect().top - before)).toBeLessThan(3))
    await userEvent.click(canvas.getByRole('button', { name: /^Back/ }))
    const row = await canvas.findByRole('button', { name: /^Text.*125%$/ })
    await waitFor(() => expect(row).toHaveFocus())
  },
}

/** A setting on a page is new: its row carries the pill until the page is opened. */
export const NewInsideAPage: Story = {
  render: () => (
    <NewSettingsContext value={new Set(['reduce-motion', 'text-size', 'series-page-width', 'discover-weekly-notifications'])}>
      <Layout />
    </NewSettingsContext>
  ),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('button', { name: /^Series page New/ })).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: /^Motion/ }))
    await expect(await canvas.findByText('Reduce motion')).toBeVisible()
  },
}

/** Without the right to change the content rating, and with a bell that has no admin events. */
export const Member: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Events Bell/ })).toBeVisible()
  },
}

/** The palette, the New tab and a guide's link name any of these: each lands on something in sight. */
export const EveryLinkLands: Story = {
  play: async (context) => {
    await Usual.play!(context)
    for (const { id, within: card } of SETTINGS_ENTRIES.filter((entry) => entry.tab === 'preferences')) {
      announceSettingsTarget(id)
      await waitFor(() => {
        const anchor = settingAnchor(id, card)
        expect(anchor, id).not.toBeNull()
        expect(anchor!.closest('[hidden], [inert]'), id).toBeNull()
        expect(anchor!.getClientRects().length, id).toBeGreaterThan(0)
      })
    }
    forgetSettingsTarget()
  },
}

export const Phone: Story = {
  ...onPhone(),
  play: async (context) => {
    await Usual.play!(context)
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth)
  },
}

export const RightToLeft: Story = {
  render: () => (
    <DirectionProvider initialDirection="rtl" detectDirection={false}>
      <div dir="rtl" style={{ display: 'grid', gridTemplateColumns: 'minmax(0, 1fr)', gap: 32 }}>
        <Layout />
      </div>
    </DirectionProvider>
  ),
  play: Usual.play,
}
