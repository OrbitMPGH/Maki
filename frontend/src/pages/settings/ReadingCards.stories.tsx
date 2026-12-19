import type { ComponentType } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { getHang, getJson, putJson } from '../../../.storybook/mocks/api'
import * as d from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, clickBtn, clickRole, isChecked, isDisabled, isEnabled, noRole, noText, seeRole, seeText, textPlay,
  withMaxWidth, type Scope,
} from '../../../.storybook/storyHelpers'
import { KavitaSyncSection, KoreaderSyncSection, OpdsSection } from './ReadingCards'

const meta = {
  component: KavitaSyncSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(820)],
} satisfies Meta<typeof KavitaSyncSection>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const make = (Comp?: ComponentType) => (fn: (ctx: PlayCtx) => Promise<unknown>, ...h: HttpHandler[]): Story => ({
  ...(Comp ? { render: () => <Comp /> } : {}),
  ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}),
  play: async (ctx) => { await fn(ctx) },
})
const reader = (patch: Partial<typeof d.readerSettings>) => getJson('/settings/reader', { ...d.readerSettings, ...patch })
const opdsEnableRes = putJson('/settings/opds', { ...d.opdsOn, tokenPrefix: 'd4e8b1', feedUrl: '/api/v1/opds/d4e8b1aa90c25f73e6b0' })
const hasCopy = async (c: Scope, re: RegExp) => expect(await c.findByRole('button', { name: re })).toBeInTheDocument()
async function visibleDialog(el: HTMLElement) {
  const dlg = await bodyOf(el).findByRole('dialog')
  await waitFor(() => expect(dlg).toBeVisible())
  return within(dlg)
}

const kavita = make()
export const KavitaSyncConnected = kavita(async ({ canvas }) => {
  await seeText(canvas, 'Connected to Kavita.', /912 chapters marked read across 38 series/)
  await isChecked(canvas, 'switch', /^Send read marks to Kavita/)
})
export const KavitaSyncBelongsToAnotherAccount = kavita(async ({ canvas }) => {
  await seeText(canvas, /belongs to another Maki account/)
  await isDisabled(canvas, 'switch', /^Send read marks to Kavita/)
  await noRole(canvas, 'button', 'Import read status')
}, reader({ kavitaUserId: 7 }))
export const KavitaSyncNotAdminKey = kavita(textPlay(/Kavita only sends reading updates to admin accounts/), reader({ kavitaLive: 'NotAdmin' }))
export const KavitaSyncUnreachable = kavita(textPlay(/Can't reach Kavita right now/), reader({ kavitaLive: 'Unreachable' }))
export const KavitaSyncConnecting = kavita(textPlay('Connecting to Kavita…'), reader({ kavitaLive: 'Connecting' }))
export const KavitaImportRunning = kavita(
  textPlay('Reading progress from Kavita…'),
  getJson('/reader/import/kavita', { running: true, finishedAt: null, result: null, error: null }),
)
export const KavitaImportFailed = kavita(textPlay(/Could not read progress for/, /\+2 more/), getJson('/reader/import/kavita', {
  running: false, finishedAt: '2026-10-18T20:00:00Z', error: null,
  result: {
    seriesMatched: 30, chaptersMarked: 410, seriesUnmatched: 2, seriesFailed: 7,
    failedTitles: ['Lanterns Over Kasumi', 'The Ninth Kitchen', 'Iron Petal Academy', 'Snowfield Letters', 'Bluefin Boys', 'Clockwork Tea House', 'Neon Shrine Maiden'],
  },
}))
export const KavitaSyncHiddenWithoutKavita = kavita(
  ({ canvas }) => waitFor(() => expect(canvas.queryByRole('heading', { name: 'Kavita read sync' })).toBeNull()),
  getJson('/reader/used', { used: true, kavita: false }),
)

const opds = make(OpdsSection)
export const OpdsEnabled = opds(async ({ canvas }) => {
  await seeText(canvas, 'a91f3c…')
  await seeRole(canvas, 'button', 'Regenerate')
  await isChecked(canvas, 'switch', /^Track reading progress from OPDS/)
})
export const OpdsKomgaEnabled = opds(async ({ canvas }) => {
  await isChecked(canvas, 'switch', /^Komga-compatible API/)
  await hasCopy(canvas, /^Copy .*\/komga$/)
  await seeText(canvas, /last part of your feed URL/)
}, getJson('/settings/opds', { ...d.opdsOn, komga: true }))
export const OpdsDisabled = opds(async ({ canvas }) => {
  await isChecked(canvas, 'switch', /^Enable the OPDS catalogue/, false)
  await noText(canvas, 'Feed URL')
}, getJson('/settings/opds', d.opdsOff))
export const OpdsFirstEnableShowsFeedUrlOnce = opds(async ({ canvas, canvasElement, userEvent }) => {
  await clickRole(canvas, userEvent, 'switch', /^Enable the OPDS catalogue/)
  const dlg = await visibleDialog(canvasElement)
  await userEvent.type(await dlg.findByLabelText('Your password'), 'correct horse')
  await clickBtn(dlg, userEvent, 'Enable')
  await seeText(canvas, /Copy this now/)
  await hasCopy(canvas, /^Copy .*\/api\/v1\/opds\/d4e8b1aa90c25f73e6b0$/)
}, getJson('/settings/opds', d.opdsOff), opdsEnableRes)
export const OpdsRegenerate = opds(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Regenerate')
  const dlg = await visibleDialog(canvasElement)
  await isDisabled(dlg, 'button', 'Regenerate')
  await userEvent.type(await dlg.findByLabelText('Your password'), 'correct horse')
  await clickBtn(dlg, userEvent, 'Regenerate')
  await hasCopy(canvas, /^Copy .*\/f07be2c19a44d85e7a30$/)
})
export const OpdsEnableWithRecentSso = opds(async ({ canvas, canvasElement, userEvent }) => {
  await clickRole(canvas, userEvent, 'switch', /^Enable the OPDS catalogue/)
  const dlg = await visibleDialog(canvasElement)
  await seeRole(dlg, 'button', 'Enable')
  await expect(dlg.queryByLabelText('Your password')).toBeNull()
  await isEnabled(dlg, 'button', 'Enable')
  await clickBtn(dlg, userEvent, 'Enable')
  await hasCopy(canvas, /^Copy .*\/api\/v1\/opds\/d4e8b1aa90c25f73e6b0$/)
}, getJson('/account/mint-proof', d.mintSsoFresh), getJson('/settings/opds', d.opdsOff), opdsEnableRes)
export const OpdsRegenerateWithStaleSso = opds(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Regenerate')
  const dlg = await visibleDialog(canvasElement)
  await seeText(dlg, /needs a sign-in from the last 10 minutes/)
  await expect((await dlg.findByRole('link', { name: 'Sign in again' })).getAttribute('href')).toMatch(/^\/api\/v1\/auth\/oidc\/challenge\?returnUrl=.*%23opds$/)
  await expect(dlg.queryByLabelText('Your password')).toBeNull()
  await isDisabled(dlg, 'button', 'Regenerate')
}, getJson('/account/mint-proof', d.mintSsoStale))
export const OpdsLoading = opds(({ canvas }) => isChecked(canvas, 'switch', /^Enable the OPDS catalogue/, false), getHang('/settings/opds'))

const koreader = make(KoreaderSyncSection)
export const KoreaderSyncReady = koreader(async ({ canvas }) => {
  await hasCopy(canvas, /^Copy .*\/api\/v1\/kosync$/)
  await seeText(canvas, /Set Document matching method to Binary/)
})
export const KoreaderSyncNeedsOpds = koreader(async ({ canvas }) => {
  await seeText(canvas, /Turn on the OPDS catalogue first/)
  await noText(canvas, 'Sync server')
}, getJson('/settings/opds', d.opdsOff))
