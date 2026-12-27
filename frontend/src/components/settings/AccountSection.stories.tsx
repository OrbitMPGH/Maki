import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { adminMe, api, failWith, signedInAs } from '../../../.storybook/mocks/api'
import { mintSsoFresh, mintSsoStale, twoFactorOff, twoFactorOn } from '../../../.storybook/mocks/settings/data'
import { ApiKeysSection, SignInSection } from './AccountSection'

const meta = {
  component: SignInSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 820 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof SignInSection>

export default meta
type Story = StoryObj<typeof meta>

async function openRow(canvas: ReturnType<typeof within>, userEvent: { click: (el: Element) => Promise<void> }, name: RegExp | string) {
  const head = await canvas.findByRole('button', { name })
  if (head.getAttribute('aria-expanded') !== 'true') await userEvent.click(head)
}

async function dialogOf(canvasElement: HTMLElement) {
  const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
  await waitFor(() => expect(dialog).toBeVisible())
  return within(dialog)
}

export const SignIn: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('maki')).toBeVisible()
    await expect(await canvas.findByText('Administrator')).toBeVisible()
    await expect(await canvas.findByText('Two-factor authentication')).toBeVisible()
    await expect(await canvas.findByText('Not set up')).toBeVisible()
    await expect(await canvas.findByText('Set')).toBeVisible()
    await expect(await canvas.findByText(/Not linked yet/)).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Sign out everywhere else' })).toBeVisible()
  },
}

export const SignInReader: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('reader')).toBeVisible()
    await expect(canvas.queryByText('Administrator')).toBeNull()
  },
}

export const ChangePassword: Story = {
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Password/)
    const change = await canvas.findByRole('button', { name: 'Change' })
    await waitFor(() => expect(change).toHaveAttribute('aria-disabled', 'true'))
    await userEvent.type(await canvas.findByLabelText('Current'), 'old-password')
    await userEvent.type(await canvas.findByLabelText('New'), 'a-much-longer-password')
    await waitFor(() => expect(change).toHaveAttribute('aria-disabled', 'false'))
    await userEvent.click(change)
    await expect(await within(document.body).findByText('Password changed. Other devices have been signed out.')).toBeVisible()
  },
}

export const ChangePasswordTooShort: Story = {
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Password/)
    await userEvent.type(await canvas.findByLabelText('Current'), 'old-password')
    await userEvent.type(await canvas.findByLabelText('New'), 'short')
    const change = canvas.getByRole('button', { name: 'Change' })
    await waitFor(() => expect(change).toHaveAttribute('aria-disabled', 'true'))
    // A disabled button gets no hover, so the reason only shows because it stays enabled underneath.
    await userEvent.hover(change)
    await expect(
      await within(document.body).findByText('The new password needs at least 10 characters'),
    ).toBeVisible()
  },
}

export const TwoFactorEnabled: Story = {
  parameters: { msw: settingsMsw(http.get(api('/account/2fa'), () => HttpResponse.json(twoFactorOn))) },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('On')).toBeVisible()
    await expect(await canvas.findByText('8 recovery codes left. A new set replaces the old codes.')).toBeVisible()
    await openRow(canvas, userEvent, /^Two-factor/)
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Disable' })).toBeDisabled())
  },
}

export const TwoFactorDisable: Story = {
  parameters: { msw: settingsMsw(http.get(api('/account/2fa'), () => HttpResponse.json(twoFactorOn))) },
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Two-factor/)
    await userEvent.type(await canvas.findByLabelText('Confirm your password to turn it off'), 'my-password')
    await userEvent.click(await canvas.findByRole('button', { name: 'Disable' }))
    await expect(await within(document.body).findByText('Two-factor authentication disabled')).toBeVisible()
  },
}

export const TwoFactorSetup: Story = {
  play: async ({ canvas, userEvent }) => {
    await openRow(canvas, userEvent, /^Two-factor/)
    await userEvent.click(await canvas.findByRole('button', { name: 'Set up' }))
    await expect(await canvas.findByText('JBSW Y3DP EHPK 3PXP')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Verify and enable' })).toBeVisible()
  },
}

export const TwoFactorEnableShowsRecoveryCodes: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openRow(canvas, userEvent, /^Two-factor/)
    await userEvent.click(await canvas.findByRole('button', { name: 'Set up' }))
    await userEvent.type(await canvas.findByLabelText('Code from your app'), '123456')
    await userEvent.type(await canvas.findByLabelText('Your password'), 'my-password')
    await userEvent.click(await canvas.findByRole('button', { name: 'Verify and enable' }))
    const codes = await within(canvasElement.ownerDocument.body).findByText(/a1b2-c3d4/)
    await waitFor(() => expect(codes).toBeVisible())
    await expect(await within(canvasElement.ownerDocument.body).findByRole('button', { name: 'I have saved them' })).toBeVisible()
  },
}

export const TwoFactorWithoutPasswordLogin: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/account/2fa'), () => HttpResponse.json({ ...twoFactorOff, available: false, hasPassword: false })),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('This account has no password login for two-factor to protect.')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Set up' })).toBeNull()
    // No current password to type, so the password row does not open.
    await expect(canvas.queryByRole('button', { name: /^Password/ })).toBeNull()
  },
}

export const TwoFactorDelegatedToSso: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/account/2fa'), () => HttpResponse.json({ ...twoFactorOff, ssoDelegated: true }))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Sign-in relies on your identity provider/)).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Set up' })).toBeNull()
  },
}

export const SsoLinked: Story = {
  parameters: {
    msw: settingsMsw(signedInAs({ ...adminMe, oidcLinked: true, oidcUserName: 'maki@sso.example.test' })),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Linked')).toBeVisible()
    await expect(await canvas.findByText('maki@sso.example.test')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Remove' })).toBeVisible()
  },
}

export const SsoLinkedJustNow: Story = {
  parameters: { router: { initialEntries: ['/settings?oidcLinked=1'] } },
  play: async ({ canvas }) => {
    await expect(await within(document.body).findByText('Single sign-on linked to your account')).toBeVisible()
    await expect(await canvas.findByText(/Not linked yet/)).toBeVisible()
  },
}

export const SsoLinkDenied: Story = {
  parameters: { router: { initialEntries: ['/settings?oidcLinkError=access_denied'] } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Single sign-on')).toBeVisible()
    await waitFor(() => expect(within(document.body).queryAllByRole('alert').length).toBeGreaterThan(0))
  },
}

export const SignOutOtherSessions: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Sign out everywhere else' }))
    await expect(await within(document.body).findByText('Other sessions signed out')).toBeVisible()
  },
}

export const ApiKeysList: Story = {
  render: () => <ApiKeysSection />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Home automation')).toBeVisible()
    await expect(await canvas.findByText('Old laptop')).toBeVisible()
    await expect(await canvas.findByText('Revoked')).toBeVisible()
    // The OPDS feed key is managed on the OPDS card, not listed here.
    await expect(canvas.queryByText('Reading app')).toBeNull()
  },
}

export const ApiKeysEmpty: Story = {
  render: () => <ApiKeysSection />,
  parameters: { msw: settingsMsw(http.get(api('/account/apikeys'), () => HttpResponse.json([]))) },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText(/No keys yet/)).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'New key' }))
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Create' })).toHaveAttribute('aria-disabled', 'true'))
  },
}

export const ApiKeyCreateShowsSecretOnce: Story = {
  render: () => <ApiKeysSection />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'New key' }))
    await userEvent.type(await canvas.findByLabelText('Name'), 'Phone reader')
    await userEvent.type(await canvas.findByLabelText('Your password'), 'my-password')
    await userEvent.click(await canvas.findByRole('button', { name: 'Create' }))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByText('mk_9z8y_example-secret-shown-once')).toBeVisible()
    await userEvent.click(await dialog.findByRole('button', { name: 'I have copied it' }))
    await waitFor(() => expect(within(canvasElement.ownerDocument.body).queryByRole('dialog')).toBeNull())
  },
}

export const ApiKeyCreateWithRecentSso: Story = {
  render: () => <ApiKeysSection />,
  parameters: { msw: settingsMsw(http.get(api('/account/mint-proof'), () => HttpResponse.json(mintSsoFresh))) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'New key' }))
    await userEvent.type(await canvas.findByLabelText('Name'), 'Phone reader')
    await expect(canvas.queryByLabelText('Your password')).toBeNull()
    await userEvent.click(await canvas.findByRole('button', { name: 'Create' }))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByText('mk_9z8y_example-secret-shown-once')).toBeVisible()
  },
}

export const ApiKeyCreateWithStaleSso: Story = {
  render: () => <ApiKeysSection />,
  parameters: { msw: settingsMsw(http.get(api('/account/mint-proof'), () => HttpResponse.json(mintSsoStale))) },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'New key' }))
    await userEvent.type(await canvas.findByLabelText('Name'), 'Phone reader')
    await expect(await canvas.findByText(/needs a sign-in from the last 10 minutes/)).toBeVisible()
    const again = await canvas.findByRole('link', { name: 'Sign in again' })
    await expect(again.getAttribute('href')).toMatch(/^\/api\/v1\/auth\/oidc\/challenge\?returnUrl=.*%23api-keys$/)
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Create' })).toHaveAttribute('aria-disabled', 'true'))
    await expect(canvas.queryByLabelText('Your password')).toBeNull()
  },
}

export const ApiKeyRevokeConfirm: Story = {
  render: () => <ApiKeysSection />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Revoke' }))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByText('Revoke Home automation?')).toBeVisible()
    await userEvent.click(await dialog.findByRole('button', { name: 'Revoke' }))
    await waitFor(() => expect(within(canvasElement.ownerDocument.body).queryByRole('dialog')).toBeNull())
  },
}

export const ApiKeyCreateRejected: Story = {
  render: () => <ApiKeysSection />,
  parameters: {
    msw: settingsMsw(http.post(api('/account/apikeys'), () => failWith(403, 'That password is not right.'))),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'New key' }))
    await userEvent.type(await canvas.findByLabelText('Name'), 'Phone reader')
    await userEvent.type(await canvas.findByLabelText('Your password'), 'wrong')
    await userEvent.click(await canvas.findByRole('button', { name: 'Create' }))
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Create' })).toBeEnabled())
    await expect(within(canvasElement.ownerDocument.body).queryByRole('dialog')).toBeNull()
  },
}
