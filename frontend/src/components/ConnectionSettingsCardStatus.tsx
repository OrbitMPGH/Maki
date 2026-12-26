import { useContext, type ReactNode } from 'react'
import { Text, type MantineSpacing } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useConnectionTest, type ConnectionTestKey, type ConnectionTestStatus } from '../api/hooks'
import { TestingServiceContext } from './settings/serviceRows'
import { MetaList } from './ui/MetaList'
import { StatusDot } from './ui/StatusDot'
import { TimeAgo } from './ui/TimeAgo'
import { relativeTime } from './ui/time'

/**
 * Where a connection stands, as a dot and a word for the card's head: the same words Trackers and
 * notification connections use. Says nothing until the test results load.
 */
export function ConnectionStatus({
  testKey,
  configured = true,
  unneeded = false,
}: {
  testKey: ConnectionTestKey | undefined
  /** False while the connection has no address saved yet. */
  configured?: boolean
  /** Nothing here would use it, so one that is not set up is nothing to do. */
  unneeded?: boolean
}) {
  const { t } = useLingui()
  const { status, loaded } = useConnectionTest(testKey)
  const testing = useContext(TestingServiceContext)
  if (!loaded || !testKey) return null
  if (testing === testKey) {
    return (
      <StatusDot tone="info" live>
        {t`Testing`}
      </StatusDot>
    )
  }
  if (!configured && unneeded) return <StatusDot tone="neutral">{t`Not needed`}</StatusDot>
  return <ConnectionStatusView status={status} configured={configured} />
}

export function ConnectionStatusView({
  status,
  configured = true,
}: {
  status: ConnectionTestStatus | null
  configured?: boolean
}) {
  const { t } = useLingui()
  const [tone, label] = !configured
    ? ['neutral', t`Not set up`]
    : !status
      ? ['neutral', t`Not tested`]
      : status.ok
        ? ['ok', t`Connected`]
        : ['danger', t`Failing`]
  const when = configured && status ? relativeTime(status.testedAt) : null
  return (
    <StatusDot tone={tone} role="status" data-tip={when ? t`Tested ${when}` : undefined}>
      {label}
    </StatusDot>
  )
}

/** The end of a service's open row: how the last Test went, and Test. Save and Discard come under it. */
export function ConnectionTestFoot({ testKey, children }: { testKey: ConnectionTestKey | undefined; children: ReactNode }) {
  return (
    <div className="service-foot">
      <ConnectionTestDetail testKey={testKey} mt={0} />
      <div className="service-foot-actions">{children}</div>
    </div>
  )
}

/** When the last Test ran, and why it failed if it did, under the card's fields. */
export function ConnectionTestDetail({ testKey, mt = 'sm' }: { testKey: ConnectionTestKey | undefined; mt?: MantineSpacing }) {
  const { status } = useConnectionTest(testKey)
  if (!testKey || !status) return null
  return (
    <Text component="div" size="xs" c="var(--ink-3)" mt={mt} className="connection-test-line">
      <MetaList
        inline
        items={[
          !status.ok && status.message,
          <Trans key="when">
            Tested <TimeAgo value={status.testedAt} />
          </Trans>,
        ]}
      />
    </Text>
  )
}
