import { useEffect, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { Button, Center, Checkbox, Divider, PasswordInput, PinInput, Skeleton, Stack, Text, TextInput } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { AuthError, AuthFrame } from '../components/auth/AuthFrame'
import { useLogin, useVerifyTwoFactor } from '../api/auth'
import { getInitialize, initializeNow, type InitializeInfo } from '../api/client'
import { ssoErrorLabel } from '../api/ssoErrors'
import { useLabel } from '../i18n-context'

interface SsoInfo {
  enabled: boolean
  displayName: string
  restricted: boolean
}

const NO_SSO: SsoInfo = { enabled: false, displayName: '', restricted: false }
const ssoOf = ({ oidc }: InitializeInfo): SsoInfo => ({
  enabled: oidc.enabled,
  displayName: oidc.displayName,
  restricted: oidc.localLoginRestricted,
})

function ssoReturnUrl() {
  const { pathname, search } = window.location
  const params = new URLSearchParams(search)
  params.delete('ssoError')
  const query = params.toString()
  return (pathname === '/login' ? '/' : pathname) + (query ? `?${query}` : '')
}

export function LoginPage() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [code, setCode] = useState('')
  const [rememberMachine, setRememberMachine] = useState(false)
  const [needsCode, setNeedsCode] = useState(false)
  const [useRecovery, setUseRecovery] = useState(false)
  const [showPassword, setShowPassword] = useState(false)
  const [entering, setEntering] = useState(false)
  // Read bootstrap synchronously when ready so restricted instances never flash the password form.
  const [sso, setSso] = useState<SsoInfo | null>(() => {
    const init = initializeNow()
    return init ? ssoOf(init) : null
  })

  const [searchParams, setSearchParams] = useSearchParams()
  const [ssoError] = useState(() => searchParams.get('ssoError'))

  useEffect(() => {
    if (ssoError === null) return
    setSearchParams(
      (current) => {
        const next = new URLSearchParams(current)
        next.delete('ssoError')
        return next
      },
      { replace: true },
    )
  }, [ssoError, setSearchParams])

  const beforeEnter = () => {
    setEntering(true)
    return new Promise<void>((resolve) => window.setTimeout(resolve, 500))
  }
  const login = useLogin(beforeEnter)
  const verify = useVerifyTwoFactor(beforeEnter)

  useEffect(() => {
    let active = true
    void getInitialize()
      .then((init) => { if (active) setSso(ssoOf(init)) })
      .catch(() => { if (active) setSso((current) => current ?? NO_SSO) })
    return () => { active = false }
  }, [])

  const error = login.error ?? verify.error
  const busy = login.isPending || verify.isPending
  const passwordHidden = sso !== null && sso.enabled && sso.restricted && !showPassword
  const displayName = sso?.displayName || t`Single sign-on`

  function submitPassword(event: React.FormEvent) {
    event.preventDefault()
    login.mutate(
      { username: username.trim(), password },
      {
        onSuccess: (result) => {
          if (result.requiresTwoFactor) {
            setNeedsCode(true)
            setPassword('')
          }
        },
      },
    )
  }

  function submitCode(event: React.FormEvent) {
    event.preventDefault()
    verify.mutate({ code: code.trim(), rememberMachine: !useRecovery && rememberMachine })
  }

  function resetCode(nextNeedsCode: boolean, nextRecovery: boolean) {
    setNeedsCode(nextNeedsCode)
    setUseRecovery(nextRecovery)
    setCode('')
    verify.reset()
  }

  return (
    <AuthFrame
      mood={entering ? 'pleased' : error || ssoError ? 'asking' : 'awake'}
      title={needsCode ? t`Two-factor code` : t`Sign in`}
      subtitle={
        needsCode ? (
          useRecovery ? (
            <Trans>Enter one of the recovery codes you saved when you turned on two-factor.</Trans>
          ) : (
            <Trans>Enter the 6-digit code from your authenticator app.</Trans>
          )
        ) : undefined
      }
    >
      {needsCode ? (
        <form onSubmit={submitCode}>
          <Stack>
            {useRecovery ? (
              <TextInput label={t`Recovery code`} autoComplete="off" autoFocus value={code} onChange={(e) => setCode(e.currentTarget.value)} />
            ) : (
              <>
                <Center>
                  <PinInput
                    className="auth-pin"
                    length={6}
                    type="number"
                    inputMode="numeric"
                    oneTimeCode
                    autoFocus
                    aria-label={t`Two-factor code`}
                    getInputProps={(index) => {
                      const digit = index + 1
                      return { 'aria-label': t`Digit ${digit} of 6` }
                    }}
                    value={code}
                    onChange={setCode}
                  />
                </Center>
                <Checkbox
                  label={t`Trust this device for 30 days`}
                  checked={rememberMachine}
                  onChange={(e) => setRememberMachine(e.currentTarget.checked)}
                />
              </>
            )}
            {error && <AuthError>{error.message}</AuthError>}
            <Button type="submit" color="brand" loading={busy} disabled={useRecovery ? !code.trim() : code.length < 6} fullWidth>
              <Trans>Verify</Trans>
            </Button>
            <Button variant="subtle" size="compact-sm" fullWidth onClick={() => resetCode(true, !useRecovery)}>
              {useRecovery ? <Trans>Use your authenticator app</Trans> : <Trans>Use a recovery code</Trans>}
            </Button>
            <Button variant="subtle" size="compact-sm" fullWidth onClick={() => resetCode(false, false)}>
              <Trans>Start over</Trans>
            </Button>
          </Stack>
        </form>
      ) : (
        <Stack>
          {ssoError && <AuthError>{renderLabel(ssoErrorLabel(ssoError))}</AuthError>}
          {sso?.enabled && (
            <>
              {/* Top-level navigation so the browser follows the cross-origin OIDC redirect. */}
              <Button component="a" href={`/api/v1/auth/oidc/challenge?returnUrl=${encodeURIComponent(ssoReturnUrl())}`} variant="default" fullWidth>
                <Trans>Continue with {displayName}</Trans>
              </Button>
              {!passwordHidden && <Divider label={t`or`} labelPosition="center" />}
            </>
          )}
          {sso === null ? (
            <Stack className="delayed-fallback" aria-hidden>
              {[72, 70].map((w) => (
                <Stack key={w} gap={2}>
                  <Skeleton h={12} w={w} my={5.5} />
                  <Skeleton h={36} radius="sm" />
                </Stack>
              ))}
              <Skeleton h={36} radius="sm" />
            </Stack>
          ) : passwordHidden ? (
            <Button variant="subtle" size="compact-sm" fullWidth onClick={() => setShowPassword(true)}>
              <Trans>Sign in with a password</Trans>
            </Button>
          ) : (
            <form onSubmit={submitPassword}>
              <Stack>
                {sso.enabled && sso.restricted && (
                  <Text fz="xs" c="var(--ink-3)">
                    <Trans>Password sign-in is limited to administrators on this instance.</Trans>
                  </Text>
                )}
                <TextInput
                  label={t`Username`}
                  autoComplete="username"
                  autoFocus
                  required
                  withAsterisk={false}
                  value={username}
                  onChange={(e) => setUsername(e.currentTarget.value)}
                />
                <PasswordInput
                  label={t`Password`}
                  autoComplete="current-password"
                  required
                  withAsterisk={false}
                  value={password}
                  onChange={(e) => setPassword(e.currentTarget.value)}
                />
                {error && <AuthError>{error.message}</AuthError>}
                <Button type="submit" color="brand" loading={busy} fullWidth>
                  <Trans>Sign in</Trans>
                </Button>
              </Stack>
            </form>
          )}
        </Stack>
      )}
    </AuthFrame>
  )
}
