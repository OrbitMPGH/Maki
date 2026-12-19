import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { adminMe, failApi, getJson, signedInAs } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { mintSsoFresh, mintSsoStale, twoFactorOff, twoFactorOn } from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, clickBtn, dialogOf, isDisabled, isEnabled, noRole, noText, route, seeRole, seeText, withMaxWidth,
  type ClickUser, type Scope,
} from '../../../.storybook/storyHelpers'
import { ApiKeysSection, SignInSection } from './AccountSection'

const meta = {
  component: SignInSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(820)],
} satisfies Meta<typeof SignInSection>

export default meta
type Story = StoryObj<typeof meta>

const signStory = (play: Story['play'], ...h: HttpHandler[]): Story => ({ ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}), play })
const keyStory = (play: Story['play'], ...h: HttpHandler[]): Story => ({
  render: () => <ApiKeysSection />, ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}), play,
})
async function openRow(canvas: Scope, user: ClickUser, name: RegExp | string) {
  const head = await canvas.findByRole('button', { name })
  if (head.getAttribute('aria-expanded') !== 'true') await user.click(head)
}

export const SignIn = signStory(async ({ canvas }) => {
  await seeText(canvas, 'maki', 'Administrator', 'Two-factor authentication', 'Not set up', 'Set', /Not linked yet/)
  await seeRole(canvas, 'button', 'Sign out everywhere else')
})
export const SignInReader: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => { await seeText(canvas, 'reader'); await noText(canvas, 'Administrator') },
}
export const ChangePassword = signStory(async ({ canvas, userEvent }) => {
  await openRow(canvas, userEvent, /^Password/)
  const change = await canvas.findByRole('button', { name: 'Change' })
  await waitFor(() => expect(change).toHaveAttribute('aria-disabled', 'true'))
  await userEvent.type(await canvas.findByLabelText('Current'), 'old-password')
  await userEvent.type(await canvas.findByLabelText('New'), 'a-much-longer-password')
  await waitFor(() => expect(change).toHaveAttribute('aria-disabled', 'false'))
  await userEvent.click(change)
  await seeText(bodyOf(), 'Password changed. Other devices have been signed out.')
})
export const ChangePasswordTooShort = signStory(async ({ canvas, userEvent }) => {
  await openRow(canvas, userEvent, /^Password/)
  await userEvent.type(await canvas.findByLabelText('Current'), 'old-password')
  await userEvent.type(await canvas.findByLabelText('New'), 'short')
  const change = canvas.getByRole('button', { name: 'Change' })
  await waitFor(() => expect(change).toHaveAttribute('aria-disabled', 'true'))
  await userEvent.hover(change)
  await seeText(bodyOf(), 'The new password needs at least 10 characters')
})
export const TwoFactorEnabled = signStory(async ({ canvas, userEvent }) => {
  await seeText(canvas, 'On', '8 recovery codes left. A new set replaces the old codes.')
  await openRow(canvas, userEvent, /^Two-factor/)
  await isDisabled(canvas, 'button', 'Disable')
}, getJson('/account/2fa', twoFactorOn))
export const TwoFactorDisable = signStory(async ({ canvas, userEvent }) => {
  await openRow(canvas, userEvent, /^Two-factor/)
  await userEvent.type(await canvas.findByLabelText('Confirm your password to turn it off'), 'my-password')
  await clickBtn(canvas, userEvent, 'Disable')
  await seeText(bodyOf(), 'Two-factor authentication disabled')
}, getJson('/account/2fa', twoFactorOn))
export const TwoFactorSetup = signStory(async ({ canvas, userEvent }) => {
  await openRow(canvas, userEvent, /^Two-factor/)
  await clickBtn(canvas, userEvent, 'Set up')
  await seeText(canvas, 'JBSW Y3DP EHPK 3PXP')
  await seeRole(canvas, 'button', 'Verify and enable')
})
export const TwoFactorEnableShowsRecoveryCodes = signStory(async ({ canvas, canvasElement, userEvent }) => {
  await openRow(canvas, userEvent, /^Two-factor/)
  await clickBtn(canvas, userEvent, 'Set up')
  await userEvent.type(await canvas.findByLabelText('Code from your app'), '123456')
  await userEvent.type(await canvas.findByLabelText('Your password'), 'my-password')
  await clickBtn(canvas, userEvent, 'Verify and enable')
  const body = bodyOf(canvasElement)
  await waitFor(() => expect(body.getByText(/a1b2-c3d4/)).toBeVisible())
  await seeRole(body, 'button', 'I have saved them')
})
export const TwoFactorWithoutPasswordLogin = signStory(async ({ canvas }) => {
  await seeText(canvas, 'This account has no password login for two-factor to protect.')
  await noRole(canvas, 'button', 'Set up')
}, getJson('/account/2fa', { ...twoFactorOff, available: false, hasPassword: false }))
export const TwoFactorDelegatedToSso = signStory(async ({ canvas }) => {
  await seeText(canvas, /Sign-in relies on your identity provider/)
  await noRole(canvas, 'button', 'Set up')
}, getJson('/account/2fa', { ...twoFactorOff, ssoDelegated: true }))
export const SsoLinked = signStory(async ({ canvas }) => {
  await seeText(canvas, 'Linked', 'maki@sso.example.test')
  await seeRole(canvas, 'button', 'Remove')
}, signedInAs({ ...adminMe, oidcLinked: true, oidcUserName: 'maki@sso.example.test' }))
export const SsoLinkedJustNow: Story = {
  parameters: route('/settings?oidcLinked=1'),
  play: async ({ canvas }) => {
    await seeText(bodyOf(), 'Single sign-on linked to your account')
    await seeText(canvas, /Not linked yet/)
  },
}
export const SsoLinkDenied: Story = {
  parameters: route('/settings?oidcLinkError=access_denied'),
  play: async ({ canvas }) => {
    await seeText(canvas, 'Single sign-on')
    await waitFor(() => expect(bodyOf().queryAllByRole('alert').length).toBeGreaterThan(0))
  },
}
export const SignOutOtherSessions = signStory(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Sign out everywhere else')
  await seeText(bodyOf(), 'Other sessions signed out')
})
export const ApiKeysList = keyStory(async ({ canvas }) => {
  await seeText(canvas, 'Home automation', 'Old laptop', 'Revoked')
  await noText(canvas, 'Reading app')
})
export const ApiKeysEmpty = keyStory(async ({ canvas, userEvent }) => {
  await seeText(canvas, /No keys yet/)
  await clickBtn(canvas, userEvent, 'New key')
  await waitFor(() => expect(canvas.getByRole('button', { name: 'Create' })).toHaveAttribute('aria-disabled', 'true'))
}, getJson('/account/apikeys', []))
export const ApiKeyCreateShowsSecretOnce = keyStory(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'New key')
  await userEvent.type(await canvas.findByLabelText('Name'), 'Phone reader')
  await userEvent.type(await canvas.findByLabelText('Your password'), 'my-password')
  await clickBtn(canvas, userEvent, 'Create')
  const d = await dialogOf(undefined, canvasElement)
  await seeText(d, 'mk_9z8y_example-secret-shown-once')
  await clickBtn(d, userEvent, 'I have copied it')
  await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog')).toBeNull())
})
export const ApiKeyCreateWithRecentSso = keyStory(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'New key')
  await userEvent.type(await canvas.findByLabelText('Name'), 'Phone reader')
  await expect(canvas.queryByLabelText('Your password')).toBeNull()
  await clickBtn(canvas, userEvent, 'Create')
  await seeText(await dialogOf(undefined, canvasElement), 'mk_9z8y_example-secret-shown-once')
}, getJson('/account/mint-proof', mintSsoFresh))
export const ApiKeyCreateWithStaleSso = keyStory(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'New key')
  await userEvent.type(await canvas.findByLabelText('Name'), 'Phone reader')
  await seeText(canvas, /needs a sign-in from the last 10 minutes/)
  const again = await canvas.findByRole('link', { name: 'Sign in again' })
  await expect(again.getAttribute('href')).toMatch(/^\/api\/v1\/auth\/oidc\/challenge\?returnUrl=.*%23api-keys$/)
  await waitFor(() => expect(canvas.getByRole('button', { name: 'Create' })).toHaveAttribute('aria-disabled', 'true'))
  await expect(canvas.queryByLabelText('Your password')).toBeNull()
}, getJson('/account/mint-proof', mintSsoStale))
export const ApiKeyRevokeConfirm = keyStory(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Revoke')
  const d = await dialogOf(undefined, canvasElement)
  await seeText(d, 'Revoke Home automation?')
  await clickBtn(d, userEvent, 'Revoke')
  await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog')).toBeNull())
})
export const ApiKeyCreateRejected = keyStory(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'New key')
  await userEvent.type(await canvas.findByLabelText('Name'), 'Phone reader')
  await userEvent.type(await canvas.findByLabelText('Your password'), 'wrong')
  await clickBtn(canvas, userEvent, 'Create')
  await isEnabled(canvas, 'button', 'Create')
  await noRole(bodyOf(canvasElement), 'dialog')
}, failApi('post', '/account/apikeys', 403, 'That password is not right.'))
