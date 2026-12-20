import { onVal } from '@/lib/events'
import { useEffect, useState } from 'react'
import { Button, PasswordInput, Stack, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useMintProof } from '@/api/auth'
import { Callout } from '../ui/Callout'

export function useMintConfirmation() {
  const { data, dataUpdatedAt } = useMintProof()
  const [now, setNow] = useState(() => Date.now())
  const deadline = data ? dataUpdatedAt + data.recentSignInSecondsLeft * 1000 : 0
  useEffect(() => {
    if (!data || data.proof !== 'RecentSignIn') return
    const wait = deadline - Date.now()
    if (wait <= 0) return
    const timer = window.setTimeout(() => setNow(Date.now()), wait + 250)
    return () => window.clearTimeout(timer)
  }, [data, deadline])
  const needsPassword = data?.proof === 'Password'
  const signInStale = data?.proof === 'RecentSignIn' && Math.max(now, dataUpdatedAt) >= deadline
  return {
    loaded: !!data, needsPassword, signInStale, canSignInAgain: data?.canSignInAgain ?? false,
    ready: (password: string) => !!data && (needsPassword ? password.length > 0 : !signInStale),
  }
}

export function MintPasswordField({ value, onChange }: { value: string; onChange: (value: string) => void }) {
  const { t } = useLingui()
  return <PasswordInput label={t`Your password`} autoComplete="current-password" value={value} onChange={onVal(onChange)} />
}

export function RecentSignInNotice({ canSignInAgain, anchor }: { canSignInAgain: boolean; anchor: string }) {
  const { pathname, search } = window.location
  const returnUrl = `${pathname}${search}#${anchor}`
  return (
    <Callout tone="warn" role="alert">
      <Stack gap="xs" align="flex-start">
        <Text size="sm">
          {canSignInAgain ? (<Trans>You sign in with single sign-on, so this needs a sign-in from the last 10 minutes.</Trans>) : (
            <Trans>
              This needs a sign-in from the last 10 minutes. Sign out and sign in again, then come back here.
            </Trans>
          )}
        </Text>
        {canSignInAgain && (
          <Button component="a" href={`/api/v1/auth/oidc/challenge?returnUrl=${encodeURIComponent(returnUrl)}`} size="compact-sm" variant="light"><Trans>Sign in again</Trans></Button>
        )}
      </Stack>
    </Callout>
  )
}
