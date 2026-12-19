import type { ComponentType } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { getFail, getHang, getJson, spyJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { hostDesktop, oidcSettings, securitySettings } from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, calledWith, clickBtn, isChecked, noRole, noText, openDialog, seeRole, seeText, withMaxWidth,
  type ClickUser, type Scope,
} from '../../../.storybook/storyHelpers'
import { NetworkSection, OidcSection, SecuritySection, SignInPageSection } from './SecuritySection'

const meta = {
  component: SecuritySection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(820)],
} satisfies Meta<typeof SecuritySection>

export default meta
type Story = StoryObj<typeof meta>

const msw = (...h: HttpHandler[]) => (h.length ? { parameters: { msw: settingsMsw(...h) } } : {})
const make = (Comp?: ComponentType) => (play: Story['play'], ...h: HttpHandler[]): Story => ({
  ...(Comp ? { render: () => <Comp /> } : {}), ...msw(...h), play,
})
const sec = make()
const net = make(NetworkSection)
const oidc = make(OidcSection)
const openProvider = (c: Scope, u: ClickUser) => clickBtn(c, u, /OpenID Connect provider/)
const hasVal = (c: Scope, name: string | RegExp, val: string) => waitFor(() => expect(c.getByRole('textbox', { name })).toHaveValue(val))

export const SignInPolicy = sec(async ({ canvas }) => {
  await canvas.findByRole('textbox', { name: /Failed sign-ins before lockout/ })
  await hasVal(canvas, /Failed sign-ins before lockout/, '5')
  await hasVal(canvas, 'Lockout duration (minutes)', '15')
  await hasVal(canvas, 'Session lifetime (days)', '30')
})
export const SignInPolicyEditSaveDiscard = sec(async ({ canvas, userEvent }) => {
  const attempts = await canvas.findByRole('textbox', { name: /Failed sign-ins before lockout/ })
  await waitFor(() => expect(attempts).toHaveValue('5'))
  await userEvent.clear(attempts)
  await userEvent.type(attempts, '8')
  await seeText(canvas, 'Unsaved')
  await clickBtn(canvas, userEvent, 'Discard')
  await waitFor(() => expect(attempts).toHaveValue('5'))
})
export const SignInPolicyLockoutOff = sec(async ({ canvas }) => {
  await canvas.findByRole('textbox', { name: /Failed sign-ins before lockout/ })
  await hasVal(canvas, /Failed sign-ins before lockout/, '0')
}, getJson('/settings/security', { ...securitySettings, lockoutMaxAttempts: 0 }))
export const SignInPolicyLoadFailed = sec(async ({ canvas }) => {
  await seeText(canvas, "Couldn't load the sign-in policy")
  await seeRole(canvas, 'button', 'Retry')
  await noRole(canvas, 'textbox', /Failed sign-ins/)
}, getFail('/settings/security'))

export const Network = net(async ({ canvas }) => {
  await isChecked(canvas, 'switch', /^Require HTTPS/, false)
  await hasVal(canvas, /^Trusted proxies/, '172.18.0.0/16')
})
export const NetworkRequireHttpsOn = net(async ({ canvas }) => {
  await canvas.findByRole('switch', { name: /^Require HTTPS/ })
  await isChecked(canvas, 'switch', /^Require HTTPS/)
}, getJson('/settings/security', { ...securitySettings, requireHttps: true }))
export const NetworkEditShowsSave = net(async ({ canvas, userEvent }) => {
  const proxies = await canvas.findByRole('textbox', { name: /^Trusted proxies/ })
  await waitFor(() => expect(proxies).toHaveValue('172.18.0.0/16'))
  await userEvent.type(proxies, ', 10.0.0.5')
  await seeText(canvas, 'Unsaved')
})
export const NetworkDockerHasNoAccessSwitch = net(async ({ canvas }) => {
  await canvas.findByRole('switch', { name: /^Require HTTPS/ })
  await noRole(canvas, 'switch', /^Allow other devices/)
})
export const NetworkDesktopAllowOtherDevices = net(async ({ canvas, userEvent }) => {
  const toggle = await canvas.findByRole('switch', { name: /^Allow other devices on your network/ })
  await waitFor(() => expect(toggle).not.toBeChecked())
  await userEvent.click(toggle)
  await seeText(canvas, 'Unsaved')
  await clickBtn(canvas, userEvent, 'Save')
  await seeText(canvas, 'Network access changes after Maki restarts.')
  await seeRole(canvas, 'button', 'Restart now')
}, getJson('/system/host', hostDesktop))

export const SignInPageTurnOnCovers = make(SignInPageSection)(async ({ canvas, userEvent }) => {
  const toggle = await canvas.findByRole('switch', { name: /^Show covers from the library/ })
  await waitFor(() => expect(toggle).not.toBeChecked())
  await userEvent.click(toggle)
  await seeText(canvas, 'Unsaved')
})

export const SingleSignOn = oidc(async ({ canvas, userEvent }) => {
  await openProvider(canvas, userEvent)
  await hasVal(canvas, 'Issuer URL', 'https://sso.example.test/application/o/maki/')
  await isChecked(canvas, 'switch', /^Enable single sign-on/)
  await expect(await canvas.findByRole('button', { name: /^Copy .*\/signin-oidc$/ })).toBeInTheDocument()
})
export const SingleSignOnLoading = oidc(async ({ canvas }) => {
  await seeRole(canvas, 'heading', 'Single sign-on')
  await noRole(canvas, 'button', /OpenID Connect provider/)
}, getHang('/settings/oidc'))
export const SingleSignOnLoadFailed = oidc(async ({ canvas }) => {
  await seeRole(canvas, 'heading', 'Single sign-on')
  await seeText(canvas, "Couldn't load the single sign-on settings")
  await seeRole(canvas, 'button', 'Retry')
}, getFail('/settings/oidc'))
export const SingleSignOnClaimsOverridePermissions = oidc(async ({ canvas, userEvent }) => {
  await openProvider(canvas, userEvent)
  await seeText(canvas, /your provider is the authority on permissions/)
})
export const SingleSignOnBreakGlass = oidc(async ({ canvas, userEvent }) => {
  await openProvider(canvas, userEvent)
  await seeText(canvas, 'MAKI_ALLOW_LOCAL_LOGIN')
  await noText(canvas, /your provider is the authority on permissions/)
}, getJson('/settings/oidc', { ...oidcSettings, oidcOnly: true, breakGlassActive: true, adminClaim: '' }))
export const SingleSignOnNotConfigured = oidc(async ({ canvas, userEvent }) => {
  await openProvider(canvas, userEvent)
  await canvas.findByRole('switch', { name: /^Enable single sign-on/ })
  await isChecked(canvas, 'switch', /^Enable single sign-on/, false)
  await hasVal(canvas, 'Issuer URL', '')
}, getJson('/settings/oidc', { ...oidcSettings, enabled: false, authority: '', clientId: '', displayName: '', adminClaim: '' }))
export const SingleSignOnIssuerChangeAsksFirst = oidc(async ({ canvas, canvasElement, userEvent }) => {
  await openProvider(canvas, userEvent)
  const issuer = await canvas.findByRole('textbox', { name: 'Issuer URL' })
  await waitFor(() => expect(issuer).toHaveValue('https://sso.example.test/application/o/maki/'))
  await userEvent.clear(issuer)
  await userEvent.type(issuer, 'https://login.other.test/')
  const d = await openDialog(canvas, userEvent, 'Save', undefined, canvasElement)
  await seeRole(d, 'button', 'Save anyway')
  await clickBtn(d, userEvent, 'Save anyway')
  await seeText(bodyOf(), 'Single sign-on saved. Restart Maki to apply it.')
})

const onOidcSave = fn()
export const SingleSignOnSaveWithoutIssuerChange: Story = {
  ...oidc(async ({ canvas, userEvent }) => {
    await openProvider(canvas, userEvent)
    const name = await canvas.findByRole('textbox', { name: 'Button label' })
    await waitFor(() => expect(name).toHaveValue('Authentik'))
    await userEvent.type(name, ' SSO')
    await clickBtn(canvas, userEvent, 'Save')
    await seeText(bodyOf(), 'Single sign-on saved. Restart Maki to apply it.')
    await calledWith(onOidcSave, { ...oidcSettings, displayName: 'Authentik SSO' })
  }, spyJson('put', '/settings/oidc', (b) => onOidcSave(b))),
  beforeEach: () => onOidcSave.mockClear(),
}
