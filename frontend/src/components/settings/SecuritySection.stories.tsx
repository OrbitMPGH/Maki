import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { expectSaveAndUndo, storedRecord } from '../../../.storybook/mocks/settings/record'
import { hostDesktop, oidcSettings, securitySettings } from '../../../.storybook/mocks/settings/data'
import { NetworkSection, OidcSection, SecuritySection, SignInPageSection } from './SecuritySection'

const meta = {
  component: SecuritySection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 820 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof SecuritySection>

export default meta
type Story = StoryObj<typeof meta>

const security = storedRecord('/settings/security', {
  requireHttps: false,
  trustedProxies: '10.4.0.0/16',
  lockoutMaxAttempts: 11,
  lockoutMinutes: 42,
  sessionDays: 77,
})
const signInPage = storedRecord('/settings/signin', { coverMosaic: false })
const oidc = storedRecord('/settings/oidc', { ...oidcSettings, autoProvision: false, clientId: 'maki-at-home' })

async function dialogOf(canvasElement: HTMLElement) {
  const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
  await waitFor(() => expect(dialog).toBeVisible())
  return within(dialog)
}

export const SignInPolicy: Story = {
  play: async ({ canvas }) => {
    const attempts = await canvas.findByRole('textbox', { name: /Failed sign-ins before lockout/ })
    await waitFor(() => expect(attempts).toHaveValue('5'))
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Lockout duration (minutes)' })).toHaveValue('15'))
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Session lifetime (days)' })).toHaveValue('30'))
  },
}

export const SignInPolicyEditSaveDiscard: Story = {
  play: async ({ canvas, userEvent }) => {
    const attempts = await canvas.findByRole('textbox', { name: /Failed sign-ins before lockout/ })
    await waitFor(() => expect(attempts).toHaveValue('5'))
    await userEvent.clear(attempts)
    await userEvent.type(attempts, '8')
    await expect(await canvas.findByText('Failed sign-ins before lockout is not saved')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Discard' }))
    await waitFor(() => expect(attempts).toHaveValue('5'))
  },
}

export const SignInPolicyLockoutOff: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/settings/security'), () => HttpResponse.json({ ...securitySettings, lockoutMaxAttempts: 0 }))),
  },
  play: async ({ canvas }) => {
    const attempts = await canvas.findByRole('textbox', { name: /Failed sign-ins before lockout/ })
    await waitFor(() => expect(attempts).toHaveValue('0'))
  },
}

export const SignInPolicyLoadFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/settings/security'), () => failWith(500))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load the sign-in policy")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(canvas.queryByRole('textbox', { name: /Failed sign-ins/ })).toBeNull()
  },
}

export const Network: Story = {
  render: () => <NetworkSection />,
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Require HTTPS/ })).not.toBeChecked())
    await waitFor(() => expect(canvas.getByRole('textbox', { name: /^Trusted proxies/ })).toHaveValue('172.18.0.0/16'))
  },
}

export const NetworkRequireHttpsOn: Story = {
  render: () => <NetworkSection />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/security'), () => HttpResponse.json({ ...securitySettings, requireHttps: true }))),
  },
  play: async ({ canvas }) => {
    const toggle = await canvas.findByRole('switch', { name: /^Require HTTPS/ })
    await waitFor(() => expect(toggle).toBeChecked())
  },
}

export const NetworkEditShowsSave: Story = {
  render: () => <NetworkSection />,
  play: async ({ canvas, userEvent }) => {
    const proxies = await canvas.findByRole('textbox', { name: /^Trusted proxies/ })
    await waitFor(() => expect(proxies).toHaveValue('172.18.0.0/16'))
    await userEvent.type(proxies, ', 10.0.0.5')
    await expect(await canvas.findByText('Trusted proxies is not saved')).toBeVisible()
  },
}

/** A wrong value here locks people out, so nothing on this card goes out before Save. */
export const NetworkWaitsForSave: Story = {
  render: () => <NetworkSection />,
  parameters: { msw: settingsMsw(...security.handlers) },
  beforeEach: () => security.reset(),
  play: async ({ canvas, userEvent }) => {
    const https = await canvas.findByRole('switch', { name: 'Require HTTPS' })
    await waitFor(() => expect(canvas.getByRole('textbox', { name: /^Trusted proxies/ })).toHaveValue('10.4.0.0/16'))
    await userEvent.click(https)
    await expect(https).toBeChecked()
    await expect(await canvas.findByText('Require HTTPS is not saved')).toBeVisible()
    await expect(security.sent).toEqual([])
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(security.sent).toEqual([{ ...security.seed, requireHttps: true }]))
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
  },
}

export const NetworkDockerHasNoAccessSwitch: Story = {
  render: () => <NetworkSection />,
  play: async ({ canvas }) => {
    await canvas.findByRole('switch', { name: /^Require HTTPS/ })
    await expect(canvas.queryByRole('switch', { name: /^Allow other devices/ })).toBeNull()
  },
}

const onNetworkAccess = fn()

export const NetworkDesktopAllowOtherDevices: Story = {
  render: () => <NetworkSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/system/host'), () => HttpResponse.json(hostDesktop)),
      http.put(api('/system/host/network'), async ({ request }) => {
        const body = (await request.json()) as { allowNetwork: boolean }
        onNetworkAccess(body)
        return HttpResponse.json({ ...hostDesktop, configuredBindAddress: '*', configuredNetworkAccess: body.allowNetwork })
      }),
    ),
  },
  beforeEach: () => onNetworkAccess.mockClear(),
  play: async ({ canvas, userEvent }) => {
    const toggle = await canvas.findByRole('switch', { name: /^Allow other devices on your network/ })
    await waitFor(() => expect(toggle).not.toBeChecked())
    await userEvent.click(toggle)
    await expect(await canvas.findByText('Allow other devices on your network is not saved')).toBeVisible()
    await expect(onNetworkAccess).not.toHaveBeenCalled()
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(onNetworkAccess).toHaveBeenCalledWith({ allowNetwork: true }))
    await expect(await canvas.findByText('Network access changes after Maki restarts.')).toBeVisible()
    await expect(canvas.getByText('Waits for a restart')).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Restart now' })).toBeVisible()
  },
}

export const SignInPageTurnOnCovers: Story = {
  render: () => <SignInPageSection />,
  parameters: { msw: settingsMsw(...signInPage.handlers) },
  beforeEach: () => signInPage.reset(),
  play: async ({ canvas, userEvent }) => {
    const toggle = await canvas.findByRole('switch', { name: /^Show covers from the library/ })
    await waitFor(() => expect(toggle).not.toBeChecked())
    await userEvent.click(toggle)
    await expectSaveAndUndo(signInPage, { coverMosaic: true }, canvas, userEvent)
  },
}

async function openProvider(canvas: ReturnType<typeof within>, userEvent: { click: (el: Element) => Promise<void> }) {
  await userEvent.click(await canvas.findByRole('button', { name: /OpenID Connect provider/ }))
}

export const SingleSignOn: Story = {
  render: () => <OidcSection />,
  play: async ({ canvas, userEvent }) => {
    await openProvider(canvas, userEvent)
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Issuer URL' })).toHaveValue('https://sso.example.test/application/o/maki/'))
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Enable single sign-on/ })).toBeChecked())
    await expect(await canvas.findByRole('button', { name: /^Copy .*\/signin-oidc$/ })).toBeInTheDocument()
  },
}

export const SingleSignOnLoading: Story = {
  render: () => <OidcSection />,
  parameters: { msw: settingsMsw(http.get(api('/settings/oidc'), () => neverResolve())) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Single sign-on' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /OpenID Connect provider/ })).toBeNull()
  },
}

export const SingleSignOnLoadFailed: Story = {
  render: () => <OidcSection />,
  parameters: { msw: settingsMsw(http.get(api('/settings/oidc'), () => failWith(500))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Single sign-on' })).toBeVisible()
    await expect(await canvas.findByText("Couldn't load the single sign-on settings")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const SingleSignOnClaimsOverridePermissions: Story = {
  render: () => <OidcSection />,
  play: async ({ canvas, userEvent }) => {
    await openProvider(canvas, userEvent)
    await expect(await canvas.findByText(/your provider is the authority on permissions/)).toBeVisible()
  },
}

export const SingleSignOnBreakGlass: Story = {
  render: () => <OidcSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/oidc'), () => HttpResponse.json({ ...oidcSettings, oidcOnly: true, breakGlassActive: true, adminClaim: '' })),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await openProvider(canvas, userEvent)
    await expect(await canvas.findByText('MAKI_ALLOW_LOCAL_LOGIN')).toBeVisible()
    await expect(canvas.queryByText(/your provider is the authority on permissions/)).toBeNull()
  },
}

export const SingleSignOnNotConfigured: Story = {
  render: () => <OidcSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/oidc'), () =>
        HttpResponse.json({ ...oidcSettings, enabled: false, authority: '', clientId: '', displayName: '', adminClaim: '' }),
      ),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await openProvider(canvas, userEvent)
    const toggle = await canvas.findByRole('switch', { name: /^Enable single sign-on/ })
    await waitFor(() => expect(toggle).not.toBeChecked())
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Issuer URL' })).toHaveValue(''))
  },
}

/** Single sign-on can lock people out, so its switches wait for Save like its fields do. */
export const SingleSignOnWaitsForSave: Story = {
  render: () => <OidcSection />,
  parameters: { msw: settingsMsw(...oidc.handlers) },
  beforeEach: () => oidc.reset(),
  play: async ({ canvas, userEvent }) => {
    await openProvider(canvas, userEvent)
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Client ID' })).toHaveValue('maki-at-home'))
    await userEvent.click(canvas.getByRole('switch', { name: /^Require single sign-on/ }))
    await expect(await canvas.findByText('Require single sign-on is not saved')).toBeVisible()
    await expect(oidc.sent).toEqual([])
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(oidc.sent).toEqual([{ ...oidc.seed, oidcOnly: true }]))
  },
}

export const SingleSignOnIssuerChangeAsksFirst: Story = {
  render: () => <OidcSection />,
  parameters: { msw: settingsMsw(...oidc.handlers) },
  beforeEach: () => oidc.reset(),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openProvider(canvas, userEvent)
    const issuer = await canvas.findByRole('textbox', { name: 'Issuer URL' })
    await waitFor(() => expect(issuer).toHaveValue('https://sso.example.test/application/o/maki/'))
    await userEvent.clear(issuer)
    await userEvent.type(issuer, 'https://login.other.test/')
    await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByRole('button', { name: 'Save anyway' })).toBeVisible()
    await expect(oidc.sent).toEqual([])
    await userEvent.click(await dialog.findByRole('button', { name: 'Save anyway' }))
    await waitFor(() => expect(oidc.sent).toEqual([{ ...oidc.seed, authority: 'https://login.other.test/' }]))
  },
}

export const SingleSignOnSaveWithoutIssuerChange: Story = {
  render: () => <OidcSection />,
  parameters: { msw: settingsMsw(...oidc.handlers) },
  beforeEach: () => oidc.reset(),
  play: async ({ canvas, userEvent }) => {
    await openProvider(canvas, userEvent)
    const name = await canvas.findByRole('textbox', { name: 'Button label' })
    await waitFor(() => expect(name).toHaveValue('Authentik'))
    await userEvent.type(name, ' SSO')
    await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
    await waitFor(() => expect(oidc.sent).toEqual([{ ...oidc.seed, displayName: 'Authentik SSO' }]))
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
  },
}
