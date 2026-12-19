import { useState } from 'react'
import { Button, List, PasswordInput, Stack, TextInput } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { AuthError, AuthFrame } from '../components/auth/AuthFrame'
import { IconAlertTriangle } from '../lib/icons'
import { useSetup } from '../api/auth'

// Matches the server's Identity policy so validation triggers before a round trip.
const MIN_PASSWORD_LENGTH = 10

export function SetupAccountPage() {
  const { t } = useLingui()
  const [username, setUsername] = useState('admin')
  const [password, setPassword] = useState('')
  const [confirm, setConfirm] = useState('')
  const [passwordLeft, setPasswordLeft] = useState(false)
  const [confirmLeft, setConfirmLeft] = useState(false)
  const setup = useSetup()

  const mismatch = confirm.length > 0 && password !== confirm
  const tooShort = password.length > 0 && password.length < MIN_PASSWORD_LENGTH
  const ready = username.trim().length > 0 && password.length >= MIN_PASSWORD_LENGTH && !mismatch

  function submit(event: React.FormEvent) {
    event.preventDefault()
    if (ready) setup.mutate({ username: username.trim(), password })
  }

  return (
    <AuthFrame
      title={t`Create your account`}
      subtitle={<Trans>This becomes the administrator account. Any existing library and history attach to it.</Trans>}
      cardFooter={
        <div>
          <div className="auth-card-note-title">
            <IconAlertTriangle size={16} aria-hidden />
            <Trans>Before exposing Maki to the internet</Trans>
          </div>
          <List fz="sm" c="var(--ink-3)" spacing={4} size="sm">
            <List.Item>
              <Trans>Put it behind HTTPS, then turn on Settings → System → Network → Require HTTPS.</Trans>
            </List.Item>
            <List.Item>
              <Trans>
                Name your reverse proxy under Trusted proxies, or rate limiting and the audit log will see the proxy
                instead of the client.
              </Trans>
            </List.Item>
            <List.Item>
              <Trans>Add two-factor authentication under Settings → Account → Sign-in.</Trans>
            </List.Item>
          </List>
        </div>
      }
    >
      <form onSubmit={submit}>
        <Stack>
          <TextInput
            label={t`Username`}
            autoComplete="username"
            autoFocus
            required
            value={username}
            onChange={(e) => setUsername(e.currentTarget.value)}
          />
          <PasswordInput
            label={t`Password`}
            description={t`At least ${MIN_PASSWORD_LENGTH} characters. No symbol rules.`}
            autoComplete="new-password"
            required
            error={tooShort && passwordLeft ? t`Use at least ${MIN_PASSWORD_LENGTH} characters` : null}
            value={password}
            onChange={(e) => setPassword(e.currentTarget.value)}
            onBlur={() => setPasswordLeft(true)}
          />
          <PasswordInput
            label={t`Confirm password`}
            autoComplete="new-password"
            required
            error={mismatch && (confirmLeft || confirm.length >= password.length) ? t`Passwords do not match` : null}
            value={confirm}
            onChange={(e) => setConfirm(e.currentTarget.value)}
            onBlur={() => setConfirmLeft(true)}
          />
          {setup.error && <AuthError>{setup.error.message}</AuthError>}
          <Button type="submit" color="brand" loading={setup.isPending} disabled={!ready} fullWidth>
            <Trans>Create account</Trans>
          </Button>
        </Stack>
      </form>
    </AuthFrame>
  )
}
