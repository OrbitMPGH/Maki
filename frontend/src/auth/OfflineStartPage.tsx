import { useEffect, useRef, useState } from 'react'
import { Button, Stack, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconCloudOff } from '../lib/icons'
import { AuthFrame } from '../components/auth/AuthFrame'
import { useConnectivity } from '../lib/connectivity'
import { useAuth } from './AuthProvider'
import { Note } from '../components/ui/Note'

const RETRY_MS = 30_000

/**
 * The first load with the server unreachable and nothing saved on this device: there is no
 * identity to boot with, and a login form here could only fail. Tries again on its own while open.
 */
export function OfflineStartPage() {
  const { t } = useLingui()
  const { retry } = useAuth()
  const connectivity = useConnectivity()
  const retryRef = useRef(retry)
  useEffect(() => {
    retryRef.current = retry
  }, [retry])
  // A press that answers offline again says so, or the button reads as having done nothing.
  const [checking, setChecking] = useState(false)
  const [stillOffline, setStillOffline] = useState(false)
  const tryNow = async () => {
    setChecking(true)
    await retry()
    setChecking(false)
    setStillOffline(true)
  }

  useEffect(() => {
    if (connectivity === 'online') void retryRef.current()
    const timer = window.setInterval(() => void retryRef.current(), RETRY_MS)
    return () => window.clearInterval(timer)
  }, [connectivity])

  return (
    <AuthFrame title={t`You're offline`} mood="asleep">
      <Stack>
        <Text size="sm" c="var(--ink-2)">
          <Trans>Nothing is saved on this device yet.</Trans>
        </Text>
        <div className="auth-retry-line">
          <IconCloudOff size={16} aria-hidden />
          <Trans>Checking again every 30 seconds</Trans>
        </div>
        {stillOffline && !checking && (
          <Note tone="warn">
            <Trans>Still can't reach the server.</Trans>
          </Note>
        )}
        <Button onClick={() => void tryNow()} loading={checking} fullWidth>
          <Trans>Try again</Trans>
        </Button>
      </Stack>
    </AuthFrame>
  )
}
