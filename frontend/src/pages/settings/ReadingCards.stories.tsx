import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, neverResolve } from '../../../.storybook/mocks/api'
import { expectSavedAtOnce, recordServer } from '../../../.storybook/mocks/record'
import { mintSsoFresh, mintSsoStale, opdsOff, opdsOn, readerSettings } from '../../../.storybook/mocks/settings/data'
import type { OpdsSettings } from '../../api/hooks'
import type { ReaderSettings } from '../../api/reader'
import { KavitaSyncSection, KoreaderSyncSection, OpdsSection } from './ReadingCards'

const meta = {
  component: KavitaSyncSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 820 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof KavitaSyncSection>

export default meta
type Story = StoryObj<typeof meta>

const reader = (patch: Partial<typeof readerSettings>) =>
  http.get(api('/settings/reader'), () => HttpResponse.json({ ...readerSettings, ...patch }))

export const KavitaSyncConnected: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Connected to Kavita.')).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Send read marks to Kavita/ })).toBeChecked())
    await expect(await canvas.findByText(/912 chapters marked read across 38 series/)).toBeVisible()
  },
}

const readerRecord = recordServer<ReaderSettings>('/settings/reader', {
  ...readerSettings,
  defaults: { ...readerSettings.defaults, mode: 'vertical', pageGap: 12 },
})

/** Both switches write the record that holds the reader's own settings, so those go along unchanged. */
export const KavitaSyncSavesAtOnce: Story = {
  parameters: { msw: settingsMsw(...readerRecord.handlers) },
  beforeEach: readerRecord.reset,
  play: async ({ canvas, userEvent }) => {
    const push = await canvas.findByRole('switch', { name: 'Send read marks to Kavita' })
    await waitFor(() => expect(push).toBeEnabled())
    await expectSavedAtOnce({ canvas, userEvent }, readerRecord, () => userEvent.click(push), { pushToKavita: false })
    await userEvent.click(canvas.getByRole('switch', { name: 'Take read marks from Kavita as they happen' }))
    await waitFor(() => expect(readerRecord.stored().pullFromKavita).toBe(false))
    await expect(readerRecord.stored().pushToKavita).toBe(true)
    await expect(readerRecord.stored().defaults.pageGap).toBe(12)
  },
}

export const KavitaSyncBelongsToAnotherAccount: Story = {
  parameters: { msw: settingsMsw(reader({ kavitaUserId: 7 })) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/belongs to another Maki account/)).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Send read marks to Kavita/ })).toBeDisabled())
    await expect(canvas.queryByRole('button', { name: 'Import read status' })).toBeNull()
  },
}

export const KavitaSyncNotAdminKey: Story = {
  parameters: { msw: settingsMsw(reader({ kavitaLive: 'NotAdmin' })) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Kavita only sends reading updates to admin accounts/)).toBeVisible()
  },
}

export const KavitaSyncUnreachable: Story = {
  parameters: { msw: settingsMsw(reader({ kavitaLive: 'Unreachable' })) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Can't reach Kavita right now/)).toBeVisible()
  },
}

export const KavitaSyncConnecting: Story = {
  parameters: { msw: settingsMsw(reader({ kavitaLive: 'Connecting' })) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Connecting to Kavita…')).toBeVisible()
  },
}

export const KavitaImportRunning: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/reader/import/kavita'), () =>
        HttpResponse.json({ running: true, finishedAt: null, result: null, error: null }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Reading progress from Kavita…')).toBeVisible()
  },
}

export const KavitaImportFailed: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/reader/import/kavita'), () =>
        HttpResponse.json({
          running: false,
          finishedAt: '2026-10-18T20:00:00Z',
          result: {
            seriesMatched: 30,
            chaptersMarked: 410,
            seriesUnmatched: 2,
            seriesFailed: 7,
            failedTitles: ['Lanterns Over Kasumi', 'The Ninth Kitchen', 'Iron Petal Academy', 'Snowfield Letters', 'Bluefin Boys', 'Clockwork Tea House', 'Neon Shrine Maiden'],
          },
          error: null,
        }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Could not read progress for/)).toBeVisible()
    await expect(await canvas.findByText(/\+2 more/)).toBeVisible()
  },
}

export const KavitaSyncHiddenWithoutKavita: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/reader/used'), () => HttpResponse.json({ used: true, kavita: false }))),
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.queryByRole('heading', { name: 'Kavita read status' })).toBeNull())
  },
}

export const OpdsEnabled: Story = {
  render: () => <OpdsSection />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('a91f3c…')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Regenerate' })).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Track reading progress from OPDS/ })).toBeChecked())
  },
}

const opds = recordServer<OpdsSettings>('/settings/opds', { ...opdsOn, komga: true }, (body, stored) => ({
  ...stored,
  enabled: body.enabled,
  trackProgress: body.trackProgress,
  komga: body.komga,
}))

export const OpdsSavesAtOnce: Story = {
  render: () => <OpdsSection />,
  parameters: { msw: settingsMsw(...opds.handlers) },
  beforeEach: opds.reset,
  play: async ({ canvas, userEvent }) => {
    const catalogue = await canvas.findByRole('switch', { name: 'Enable the OPDS catalogue' })
    await waitFor(() => expect(catalogue).toBeChecked())
    await userEvent.click(catalogue)
    await waitFor(() => expect(opds.sent).toEqual([{ enabled: false, trackProgress: true, komga: true }]))
    const komga = canvas.getByRole('switch', { name: 'Komga-compatible API' })
    await waitFor(() => expect(komga).toBeDisabled())
    // Off because of the catalogue, but its own choice is kept.
    await expect(komga).toBeChecked()
    await expect(canvas.getAllByText('Turn on the OPDS catalogue first.')).toHaveLength(2)
    // The token is there already, so turning it back on asks for nothing.
    await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(opds.sent[1]).toEqual({ enabled: true, trackProgress: true, komga: true }))
  },
}

export const OpdsKomgaEnabled: Story = {
  render: () => <OpdsSection />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/opds'), () => HttpResponse.json({ ...opdsOn, komga: true }))),
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Komga-compatible API/ })).toBeChecked())
    await expect(await canvas.findByRole('button', { name: /^Copy .*\/komga$/ })).toBeInTheDocument()
    await expect(await canvas.findByText(/last part of your feed URL/)).toBeVisible()
  },
}

export const OpdsDisabled: Story = {
  render: () => <OpdsSection />,
  parameters: { msw: settingsMsw(http.get(api('/settings/opds'), () => HttpResponse.json(opdsOff))) },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Enable the OPDS catalogue/ })).not.toBeChecked())
    await expect(canvas.queryByText('Feed URL')).toBeNull()
  },
}

export const OpdsFirstEnableShowsFeedUrlOnce: Story = {
  render: () => <OpdsSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/opds'), () => HttpResponse.json(opdsOff)),
      http.put(api('/settings/opds'), () =>
        HttpResponse.json({ ...opdsOn, tokenPrefix: 'd4e8b1', feedUrl: '/api/v1/opds/d4e8b1aa90c25f73e6b0' }),
      ),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const enable = await canvas.findByRole('switch', { name: /^Enable the OPDS catalogue/ })
    await waitFor(() => expect(enable).toBeEnabled())
    await userEvent.click(enable)
    const dialog = await body.findByRole('dialog')
    await waitFor(() => expect(dialog).toBeVisible())
    await userEvent.type(await within(dialog).findByLabelText('Your password'), 'correct horse')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Enable' }))
    await expect(await canvas.findByText(/Copy this now/)).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /^Copy .*\/api\/v1\/opds\/d4e8b1aa90c25f73e6b0$/ })).toBeInTheDocument()
  },
}

export const OpdsRegenerate: Story = {
  render: () => <OpdsSection />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: 'Regenerate' }))
    const dialog = await body.findByRole('dialog')
    await waitFor(() => expect(dialog).toBeVisible())
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Regenerate' })).toBeDisabled())
    await userEvent.type(await within(dialog).findByLabelText('Your password'), 'correct horse')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Regenerate' }))
    await expect(await canvas.findByRole('button', { name: /^Copy .*\/f07be2c19a44d85e7a30$/ })).toBeInTheDocument()
    // It stays until it is said to be copied.
    await userEvent.click(canvas.getByRole('button', { name: 'I have copied it' }))
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Regenerate' })).toHaveFocus())
    await expect(canvas.queryByText(/Copy this now/)).toBeNull()
  },
}

export const OpdsEnableWithRecentSso: Story = {
  render: () => <OpdsSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/account/mint-proof'), () => HttpResponse.json(mintSsoFresh)),
      http.get(api('/settings/opds'), () => HttpResponse.json(opdsOff)),
      http.put(api('/settings/opds'), () =>
        HttpResponse.json({ ...opdsOn, tokenPrefix: 'd4e8b1', feedUrl: '/api/v1/opds/d4e8b1aa90c25f73e6b0' }),
      ),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const enable = await canvas.findByRole('switch', { name: /^Enable the OPDS catalogue/ })
    await waitFor(() => expect(enable).toBeEnabled())
    await userEvent.click(enable)
    const dialog = within(await body.findByRole('dialog'))
    await expect(await dialog.findByRole('button', { name: 'Enable' })).toBeVisible()
    await expect(dialog.queryByLabelText('Your password')).toBeNull()
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Enable' })).toBeEnabled())
    await userEvent.click(dialog.getByRole('button', { name: 'Enable' }))
    await expect(await canvas.findByRole('button', { name: /^Copy .*\/api\/v1\/opds\/d4e8b1aa90c25f73e6b0$/ })).toBeInTheDocument()
  },
}

export const OpdsRegenerateWithStaleSso: Story = {
  render: () => <OpdsSection />,
  parameters: { msw: settingsMsw(http.get(api('/account/mint-proof'), () => HttpResponse.json(mintSsoStale))) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: 'Regenerate' }))
    const dialog = within(await body.findByRole('dialog'))
    await expect(await dialog.findByText(/needs a sign-in from the last 10 minutes/)).toBeVisible()
    const again = await dialog.findByRole('link', { name: 'Sign in again' })
    await expect(again.getAttribute('href')).toMatch(/^\/api\/v1\/auth\/oidc\/challenge\?returnUrl=.*%23opds$/)
    await expect(dialog.queryByLabelText('Your password')).toBeNull()
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Regenerate' })).toBeDisabled())
  },
}

export const OpdsLoading: Story = {
  render: () => <OpdsSection />,
  parameters: { msw: settingsMsw(http.get(api('/settings/opds'), () => neverResolve())) },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Enable the OPDS catalogue/ })).not.toBeChecked())
  },
}

export const KoreaderSyncReady: Story = {
  render: () => <KoreaderSyncSection />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Copy .*\/api\/v1\/kosync$/ })).toBeInTheDocument()
    await expect(await canvas.findByText(/Set Document matching method to Binary/)).toBeVisible()
  },
}

export const KoreaderSyncNeedsOpds: Story = {
  render: () => <KoreaderSyncSection />,
  parameters: { msw: settingsMsw(http.get(api('/settings/opds'), () => HttpResponse.json(opdsOff))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Turn on the OPDS catalogue first/)).toBeVisible()
    await expect(canvas.getByRole('link', { name: 'Open Reading apps (OPDS)' })).toHaveAttribute('href', '/settings?tab=reading&s=opds')
    await expect(canvas.queryByText('Sync server')).toBeNull()
  },
}
