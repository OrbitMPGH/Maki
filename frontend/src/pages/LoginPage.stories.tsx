import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api, failWith } from '../../.storybook/mocks/api'
import { invalidateInitialize } from '../api/client'
import { LoginPage } from './LoginPage'

const meta = {
  component: LoginPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', auth: 'signedOut', router: { initialEntries: ['/'] } },
  beforeEach: () => {
    try {
      localStorage.removeItem('auth-art')
    } catch {
      /* storage unavailable */
    }
  },
} satisfies Meta<typeof LoginPage>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, canvasElement }) => {
    // The SSO button only appears once /initialize.json (MSW) has answered.
    await expect(await canvas.findByRole('link', { name: /continue with authentik/i })).toBeVisible()
    // No library art unless an admin opted in: the generated band and the mascot at size.
    await expect(canvasElement.querySelector('.auth-band-covers')).toBeNull()
    await waitFor(() => expect(canvasElement.querySelector('.auth-frame')).toHaveAttribute('data-art', 'shapes'))
  },
}

export const WrongPassword: Story = {
  parameters: {
    msw: [http.post(api('/auth/login'), () => failWith(401, 'Invalid username or password', 'error.auth.invalidCredentials'))],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.type(await canvas.findByLabelText(/username/i), 'reader')
    await userEvent.type(await canvas.findByLabelText(/password/i, { selector: 'input' }), 'not-it')
    await userEvent.click(await canvas.findByRole('button', { name: /^sign in$/i }))
    await waitFor(() => expect(canvas.getByRole('alert')).toHaveTextContent('Invalid username or password'))
    // The mascot asks what went wrong, and no field carries a red required asterisk.
    await waitFor(() => expect(canvasElement.querySelectorAll('.auth-brand-mark .brand-mood')).toHaveLength(1))
    await expect(canvasElement.querySelector('.mantine-InputWrapper-required')).toBeNull()
  },
}

export const TwoFactor: Story = {
  parameters: {
    msw: [http.post(api('/auth/login'), () => HttpResponse.json({ requiresTwoFactor: true }))],
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByLabelText(/username/i), 'reader')
    await userEvent.type(await canvas.findByLabelText(/password/i, { selector: 'input' }), 'correct')
    await userEvent.click(await canvas.findByRole('button', { name: /^sign in$/i }))
    await expect(await canvas.findByRole('heading', { name: /two-factor code/i })).toBeVisible()
    // Says where the code comes from, and switches when a recovery code is used instead.
    await expect(canvas.getByText('Enter the 6-digit code from your authenticator app.')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Use a recovery code' }))
    await expect(
      await canvas.findByText('Enter one of the recovery codes you saved when you turned on two-factor.'),
    ).toBeVisible()
  },
}

export const SsoFailed: Story = {
  parameters: { router: { initialEntries: ['/?ssoError=access_denied'] } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('alert')).toBeVisible()
  },
}

/** An admin switched on the cover mosaic: once it loads it replaces the shapes. */
export const WithLibraryCovers: Story = {
  parameters: {
    msw: [
      http.get('/initialize.json', () =>
        HttpResponse.json({
          apiRoot: '/api/v1',
          setupNeeded: false,
          signInCovers: true,
          oidc: { enabled: true, displayName: 'Authentik', localLoginRestricted: false },
        }),
      ),
    ],
  },
  // The bootstrap is cached per page load, so this story re-reads it and leaves it unread for the next.
  beforeEach: () => {
    invalidateInitialize()
    return () => invalidateInitialize()
  },
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('.auth-frame')).toHaveAttribute('data-art', 'covers'))
  },
}

/**
 * Password sign-in limited to admins: the provider button leads and the password form waits behind a
 * link. The form must not show first while the bootstrap is still on its way.
 */
export const PasswordRestricted: Story = {
  parameters: {
    msw: [
      http.get('/initialize.json', async () => {
        await delay(300)
        return HttpResponse.json({
          apiRoot: '/api/v1',
          setupNeeded: false,
          oidc: { enabled: true, displayName: 'Authentik', localLoginRestricted: true },
        })
      }),
    ],
  },
  beforeEach: () => {
    invalidateInitialize()
    return () => invalidateInitialize()
  },
  play: async ({ canvas }) => {
    await expect(canvas.queryByLabelText(/username/i)).toBeNull()
    await expect(await canvas.findByRole('button', { name: 'Sign in with a password' })).toBeVisible()
    await expect(canvas.queryByLabelText(/username/i)).toBeNull()
  },
}
