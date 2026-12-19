import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { failApi, postJson } from '../../.storybook/mocks/api'
import { clickBtn, rolePlay, route, seeRole, seeText, type ClickUser, type Scope } from '../../.storybook/storyHelpers'
import { invalidateInitialize } from '../api/client'
import { LoginPage } from './LoginPage'

const initPayload = (signInCovers: boolean, localLoginRestricted: boolean) => ({
  apiRoot: '/api/v1', setupNeeded: false, signInCovers,
  oidc: { enabled: true, displayName: 'Authentik', localLoginRestricted },
})
const resetInit = () => { invalidateInitialize(); return () => invalidateInitialize() }
async function submitLogin(canvas: Scope, user: ClickUser & { type: (el: Element, text: string) => Promise<void> }, password: string) {
  await user.type(await canvas.findByLabelText(/username/i), 'reader')
  await user.type(await canvas.findByLabelText(/password/i, { selector: 'input' }), password)
  await clickBtn(canvas, user, /^sign in$/i)
}

const meta = {
  component: LoginPage, tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', auth: 'signedOut', ...route('/') },
  beforeEach: () => { try { localStorage.removeItem('auth-art') } catch { /* storage unavailable */ } },
} satisfies Meta<typeof LoginPage>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, canvasElement }) => {
    await seeRole(canvas, 'link', /continue with authentik/i)
    await expect(canvasElement.querySelector('.auth-band-covers')).toBeNull()
    await waitFor(() => expect(canvasElement.querySelector('.auth-frame')).toHaveAttribute('data-art', 'shapes'))
  },
}
export const WrongPassword: Story = {
  parameters: { msw: [failApi('post', '/auth/login', 401, 'Invalid username or password', 'error.auth.invalidCredentials')] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await submitLogin(canvas, userEvent, 'not-it')
    await waitFor(() => expect(canvas.getByRole('alert')).toHaveTextContent('Invalid username or password'))
    await waitFor(() => expect(canvasElement.querySelectorAll('.auth-brand-mark .brand-mood')).toHaveLength(1))
    await expect(canvasElement.querySelector('.mantine-InputWrapper-required')).toBeNull()
  },
}
export const TwoFactor: Story = {
  parameters: { msw: [postJson('/auth/login', { requiresTwoFactor: true })] },
  play: async ({ canvas, userEvent }) => {
    await submitLogin(canvas, userEvent, 'correct')
    await seeRole(canvas, 'heading', /two-factor code/i)
    await expect(canvas.getByText('Enter the 6-digit code from your authenticator app.')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Use a recovery code' }))
    await seeText(canvas, 'Enter one of the recovery codes you saved when you turned on two-factor.')
  },
}
export const SsoFailed: Story = { parameters: route('/?ssoError=access_denied'), play: rolePlay('alert') }
export const WithLibraryCovers: Story = {
  parameters: { msw: [http.get('/initialize.json', () => HttpResponse.json(initPayload(true, false)))] },
  beforeEach: resetInit,
  play: async ({ canvasElement }) => { await waitFor(() => expect(canvasElement.querySelector('.auth-frame')).toHaveAttribute('data-art', 'covers')) },
}
export const PasswordRestricted: Story = {
  parameters: { msw: [http.get('/initialize.json', async () => { await delay(300); return HttpResponse.json(initPayload(false, true)) })] },
  beforeEach: resetInit,
  play: async ({ canvas }) => {
    await expect(canvas.queryByLabelText(/username/i)).toBeNull()
    await seeRole(canvas, 'button', 'Sign in with a password')
    await expect(canvas.queryByLabelText(/username/i)).toBeNull()
  },
}
