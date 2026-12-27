import { useCallback, useEffect, useState } from 'react'
import { Button, Switch } from '@mantine/core'
import { notifications } from '../../lib/toast'
import { useQueryClient } from '@tanstack/react-query'
import { Trans, useLingui } from '@lingui/react/macro'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { SecureContextNote } from './SecureContextNote'
import { SettingRow } from './SettingRow'
import { SettingsRows, SettingsRowsBlock } from './SettingsRow'
import { ThisDevice } from './ThisDevice'
import { IconDeviceMobileMessage } from '../../lib/icons'
import {
  pushPublicKeyQuery,
  toSubscriptionBody,
  useSendPushTest,
  useSubscribePush,
  useUnsubscribePush,
} from '../../api/push'
import {
  getPushSubscription,
  iosNeedsInstall,
  notificationPermission,
  pushSupported,
  requestNotificationPermission,
  subscribePush,
  unsubscribePush,
} from '../../lib/pwa/push'
import { pwaSupported } from '../../lib/pwa/serviceWorker'
import { Callout } from '../ui/Callout'

export function PushNotificationsSection() {
  const { t } = useLingui()
  const supported = pwaSupported()
  const needsInstall = supported && iosNeedsInstall()
  const ready = supported && !needsInstall && pushSupported()

  return (
    <SettingsSection
      id="push-notifications"
      title={<Trans>Push to this device</Trans>}
      description={
        <Trans>On this device, even when Maki is closed.</Trans>
      }
      panelProps={{ p: 0 }}
    >
      {ready ? (
        <PushControls />
      ) : (
        <>
          <SettingsRows>
            <SettingRow
              icon={IconDeviceMobileMessage}
              label={t`Push to this device`}
              disabled={
                !supported
                  ? t`Needs HTTPS`
                  : needsInstall
                    ? t`Needs Maki on your home screen`
                    : t`This browser does not support push notifications.`
              }
              control={<Switch checked={false} readOnly />}
            />
          </SettingsRows>
          {!supported && (
            <SettingsRowsBlock>
              <SecureContextNote />
            </SettingsRowsBlock>
          )}
          {needsInstall && (
            <SettingsRowsBlock>
              <Callout tone="info" role="alert">
                <Trans>
                  iPhone and iPad only deliver push notifications to apps added to the home screen. Add
                  Maki to your home screen, open it from there, and come back here.
                </Trans>
              </Callout>
            </SettingsRowsBlock>
          )}
        </>
      )}
    </SettingsSection>
  )
}

function PushControls() {
  const { t } = useLingui()
  const queryClient = useQueryClient()
  const [permission, setPermission] = useState(notificationPermission)
  const [enabled, setEnabled] = useState<boolean | null>(null)
  const [busy, setBusy] = useState(false)
  const subscribe = useSubscribePush()
  const unsubscribe = useUnsubscribePush()
  const sendTest = useSendPushTest()

  const refresh = useCallback(async () => {
    setPermission(notificationPermission())
    setEnabled((await getPushSubscription()) !== null)
  }, [])

  useEffect(() => {
    void refresh()
  }, [refresh])

  const blocked = permission === 'denied'

  async function enable() {
    const failed = t`This device could not subscribe to push notifications.`
    setBusy(true)
    try {
      const result = await requestNotificationPermission()
      if (result !== 'granted') return
      const { publicKey } = await queryClient.fetchQuery(pushPublicKeyQuery)
      const subscription = await subscribePush(publicKey)
      const body = subscription && toSubscriptionBody(subscription)
      if (!body) throw new Error(failed)
      try {
        await subscribe.mutateAsync(body)
      } catch (error) {
        await unsubscribePush()
        throw error
      }
    } catch (error) {
      // A failed server call has already raised its own toast. Anything else is a browser
      // error whose text is untranslated, so it gets a fixed message.
      if (error instanceof Error && error.name === 'ApiError') return
      notifications.show({ message: failed, color: 'var(--danger)' })
    } finally {
      await refresh()
      setBusy(false)
    }
  }

  async function disable() {
    setBusy(true)
    try {
      const endpoint = await unsubscribePush()
      if (endpoint) await unsubscribe.mutateAsync(endpoint)
    } catch {
      // The server call already raised its own toast.
    } finally {
      await refresh()
      setBusy(false)
    }
  }

  function test() {
    sendTest.mutate(undefined, {
      onSuccess: ({ sent, failed, error }) => {
        if (sent > 0) {
          notifications.show({ message: t`Test notification sent.`, color: 'var(--ok)' })
        } else if (failed > 0) {
          notifications.show({
            title: t`The push service did not accept the test notification.`,
            message: error ?? '',
            color: 'var(--danger)',
          })
        }
      },
    })
  }

  // The browser asks before this turns on, so there is no Undo; the hint says how it went.
  return (
    <>
      <SettingsRows>
        <SettingRow
          icon={IconDeviceMobileMessage}
          label={t`Push to this device`}
          hint={
            <ThisDevice>
              {enabled ? <Trans>Even when Maki is closed.</Trans> : <Trans>Turning it on asks your browser for permission.</Trans>}
            </ThisDevice>
          }
          disabled={
            blocked
              ? t`Blocked for Maki in your browser settings. Allow notifications there, then come back.`
              : enabled === null || busy
          }
          control={(props) => (
            <div className="setting-row-pair">
              {enabled && !blocked && (
                <Button variant="default" size="xs" onClick={test} loading={sendTest.isPending}>
                  <Trans>Send test</Trans>
                </Button>
              )}
              <Switch
                {...props}
                checked={Boolean(enabled) && !blocked}
                onChange={(e) => void (e.currentTarget.checked ? enable() : disable())}
              />
            </div>
          )}
        />
      </SettingsRows>
      {blocked && (
        <SettingsRowsBlock>
          <Callout tone="warn" role="alert">
            <Trans>
              Notifications are blocked for this site. Change the permission in your browser's site
              settings to turn them on.
            </Trans>
          </Callout>
        </SettingsRowsBlock>
      )}
    </>
  )
}
