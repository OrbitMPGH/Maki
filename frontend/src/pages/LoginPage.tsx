import { useEffect, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import {
  Button,
  Center,
  Checkbox,
  Divider,
  PasswordInput,
  PinInput,
  Skeleton,
  Stack,
  Text,
  TextInput,
} from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { AuthError, AuthFrame } from '../components/auth/AuthFrame'
import { useLogin, useVerifyTwoFactor } from '../api/auth'
import { getInitialize, initializeNow, type InitializeInfo } from '../api/client'
import { ssoErrorLabel } from '../api/ssoErrors'
import { useLabel } from '../i18n-context'

/** Where to land after SSO: the page that asked for sign-in, or the start page from /login itself. */
function ssoReturnUrl() {
  const { pathname, search } = window.location
  const params = new URLSearchParams(search)
  params.delete('ssoError')
  const query = params.toString()
  return (pathname === '/login' ? '/' : pathname) + (query ? `?${query}` : '')
}

interface SsoInfo {
  enabled: boolean
  displayName: string
  restricted: boolean
}

const NO_SSO: SsoInfo = { enabled: false, displayName: '', restricted: false }

function ssoOf(init: InitializeInfo): SsoInfo {
  return {
    enabled: init.oidc.enabled,
    displayName: init.oidc.displayName,
    restricted: init.oidc.localLoginRestricted,
  }
}

/**
 * Sign-in, outside the AppShell: there is no navigation to show before there is a session.
 *
 * Errors are whatever the server said, and the server says the same thing for every kind of failure
 * on purpose: distinguishing "no such user" from "wrong password" turns this form into an account
 * enumerator on an instance reachable from the internet.
 */
export function LoginPage() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [code, setCode] = useState('')
  const [rememberMachine, setRememberMachine] = useState(false)
  const [needsCode, setNeedsCode] = useState(false)
  // For someone who lost their authenticator: one of the codes shown when two-factor was turned on.
  const [useRecovery, setUseRecovery] = useState(false)
  // Read synchronously when the bootstrap is already in, so a restricted instance never flashes the
  // password form before swapping it for the provider button.
  const [sso, setSso] = useState<SsoInfo | null>(() => {
    const init = initializeNow()
    return init ? ssoOf(init) : null
  })

  // Whether the identity provider redirected back with a failure. Read once on mount: the server
  // puts it in the query string because the browser arrives here by a top-level navigation from
  // another origin, with no fetch waiting for a response body.
  const [searchParams, setSearchParams] = useSearchParams()
  const [ssoError] = useState(() => searchParams.get('ssoError'))

  // Dropped once read so a reload does not show an old failure, and so the page the user wanted
  // can be handed to the provider as the place to land after sign-in.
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

  // Shown only after the user asks for it when password login is provider-restricted: admins still
  // need the form, and everyone else needs to be told why it will not work for them.
  const [showPassword, setShowPassword] = useState(false)

  // The mascot smiles for a beat between a good sign-in and the app taking over the screen.
  const [entering, setEntering] = useState(false)
  const beforeEnter = () => {
    setEntering(true)
    return new Promise<void>((resolve) => window.setTimeout(resolve, 500))
  }
  const login = useLogin(beforeEnter)
  const verify = useVerifyTwoFactor(beforeEnter)

  useEffect(() => {
    let active = true
    void getInitialize()
      .then((init) => {
        if (active) setSso(ssoOf(init))
      })
      .catch(() => {
        if (active) setSso((current) => current ?? NO_SSO)
      })
    return () => {
      active = false
    }
  }, [])

  const error = login.error ?? verify.error
  const busy = login.isPending || verify.isPending
  const passwordHidden = sso !== null && sso.enabled && sso.restricted && !showPassword
  // The server sends an empty string when no admin has typed a button label: an admin's own words
  // go out verbatim, but the English default has to go through this page's own language instead.
  const displayName = sso?.displayName || t`Single sign-on`

  function submitPassword(event: React.FormEvent) {
    event.preventDefault()
    login.mutate(
      { username: username.trim(), password },
      {
        onSuccess: (result) => {
          if (result.requiresTwoFactor) {
            setNeedsCode(true)
            // Drop the password from state the moment it is no longer needed.
            setPassword('')
          }
          // On a full success AuthProvider's cached identity flips and the guard renders the app;
          // nothing to navigate here.
        },
      },
    )
  }

  function submitCode(event: React.FormEvent) {
    event.preventDefault()
    verify.mutate({ code: code.trim(), rememberMachine: !useRecovery && rememberMachine })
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
              <TextInput
                label={t`Recovery code`}
                autoComplete="off"
                autoFocus
                value={code}
                onChange={(e) => setCode(e.currentTarget.value)}
              />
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
            <Button
              type="submit"
              color="brand"
              loading={busy}
              disabled={useRecovery ? !code.trim() : code.length < 6}
              fullWidth
            >
              <Trans>Verify</Trans>
            </Button>
            <Button
              variant="subtle"
              size="compact-sm"
              fullWidth
              onClick={() => {
                setUseRecovery(!useRecovery)
                setCode('')
                verify.reset()
              }}
            >
              {useRecovery ? <Trans>Use your authenticator app</Trans> : <Trans>Use a recovery code</Trans>}
            </Button>
            <Button
              variant="subtle"
              size="compact-sm"
              fullWidth
              onClick={() => {
                setNeedsCode(false)
                setUseRecovery(false)
                setCode('')
                verify.reset()
              }}
            >
              <Trans>Start over</Trans>
            </Button>
          </Stack>
        </form>
      ) : (
        <Stack>
          {ssoError && <AuthError>{renderLabel(ssoErrorLabel(ssoError))}</AuthError>}

          {sso?.enabled && (
            <>
              {/* A link, not a fetch: the browser has to leave this origin entirely, and an
                  XHR to the challenge endpoint would only follow the redirect in the background
                  and land back here with nothing to show for it. */}
              <Button
                component="a"
                href={`/api/v1/auth/oidc/challenge?returnUrl=${encodeURIComponent(ssoReturnUrl())}`}
                variant="default"
                fullWidth
              >
                <Trans>Continue with {displayName}</Trans>
              </Button>
              {!passwordHidden && <Divider label={t`or`} labelPosition="center" />}
            </>
          )}

          {sso === null ? (
            // The password form's height while the sign-in options load, so the card does not grow
            // under the wordmark when they land.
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
