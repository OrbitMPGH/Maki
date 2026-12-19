import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { Button, List, Stack, Text, TextInput } from '@mantine/core'
import { phoneViewport } from '../../../.storybook/storyHelpers'
import { AuthError, AuthFrame } from './AuthFrame'

const form = (err?: string) => (
  <Stack>
    <TextInput label="Username" defaultValue={err ? 'reader' : undefined} />
    <TextInput label="Password" type="password" defaultValue={err ? 'wrong' : undefined} />
    {err && <AuthError>{err}</AuthError>}
    <Button fullWidth>Sign in</Button>
  </Stack>
)
const meta = {
  component: AuthFrame, tags: ['ai-generated'], parameters: { layout: 'fullscreen', auth: 'signedOut' },
  beforeEach: () => { try { localStorage.removeItem('auth-art') } catch {} },
  args: { title: 'Sign in', children: form() },
} satisfies Meta<typeof AuthFrame>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await waitFor(async () => expect(await canvas.findByRole('heading', { level: 1, name: 'Maki' })).toBeVisible())
    await expect(await canvas.findByRole('heading', { level: 2, name: 'Sign in' })).toBeVisible()
  },
}
export const WithSubtitle: Story = { args: { title: 'Create your account', subtitle: 'This becomes the administrator account. Any existing library and history attach to it.' } }
export const WithFooter: Story = {
  args: {
    title: 'Create your account',
    footer: (
      <div className="auth-note">
        <Text fz="sm" fw={600} mb={6}>Before exposing Maki to the internet</Text>
        <List fz="sm" c="var(--ink-3)" spacing={4}>
          <List.Item>Put it behind HTTPS, then turn on Require HTTPS.</List.Item>
          <List.Item>Name your reverse proxy under Trusted proxies.</List.Item>
        </List>
      </div>
    ),
  },
}
export const WithError: Story = {
  args: { children: form('Invalid username or password') },
  play: async ({ canvas }) => { await waitFor(() => expect(canvas.getByRole('alert')).toHaveTextContent('Invalid username or password')) },
}
export const AskingMood: Story = {
  args: { mood: 'asking' },
  play: async ({ canvasElement }) => { await waitFor(() => expect(canvasElement.querySelectorAll('.auth-brand-mark .brand-mood')).toHaveLength(1)) },
}
export const Mobile: Story = { ...phoneViewport }
