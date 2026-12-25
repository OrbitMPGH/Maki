import { Anchor, Button, Group, Stack, Table, Text, TextInput } from '@mantine/core'
import { IconExternalLink, IconRefresh, IconRefreshDot } from '../lib/icons'
import { notifications } from '../lib/toast'
import { memo, useState, type FormEvent } from 'react'
import {
  useScrobbleIgnore,
  useScrobbleMatch,
  useScrobbleSyncNow,
  useSeriesScrobble,
} from '../api/hooks'
import type { SeriesScrobbleServiceDto } from '../api/types'
import { Trans, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { useLabel } from '../i18n-context'
import { statusToken, trackerConnectionVisual, trackerStatusVisual } from './ui/status'
import { StatusDot } from './ui/StatusDot'
import { Panel } from './ui/Panel'
import { SectionHeader } from './ui/SectionHeader'
import { EmptyState } from './ui/EmptyState'
import { TimeAgo } from './ui/TimeAgo'
import { Tooltip } from './ui/Tooltip'

// Errors are reported globally (see main.tsx); only success needs saying here.
const notify = {
  ok: (message: string) => notifications.show({ message, color: 'var(--ok)' }),
}

/** "-> ch 12" / "ch 12, vol 2" summary for a synced service. */
function progressLabel(s: SeriesScrobbleServiceDto): string {
  const { chapter, volume } = s
  const parts: string[] = []
  if (chapter > 0) parts.push(now`Ch. ${chapter}`)
  if (volume > 0) parts.push(now`Vol. ${volume}`)
  return parts.length ? parts.join(', ') : '-'
}

function ReviewControls({
  kavitaSeriesId,
  service,
}: {
  kavitaSeriesId: number
  service: SeriesScrobbleServiceDto
}) {
  const { t } = useLingui()
  const match = useScrobbleMatch()
  const ignore = useScrobbleIgnore()
  const [manual, setManual] = useState('')

  const doMatch = (remoteId: string) =>
    match.mutate(
      { kavitaSeriesId, service: service.service, remoteId },
      { onSuccess: (r) => notify.ok(r.message) },
    )

  // Shrinkable and capped, so on a phone a long candidate title truncates instead of pushing the
  // buttons and the paste field past the edge of the table.
  return (
    <Stack gap={6} style={{ flex: '1 1 14rem', minWidth: 0 }}>
      {service.reviewCandidates.slice(0, 3).map((c) => (
        <Group key={c.id} gap={6} wrap="nowrap" style={{ minWidth: 0 }}>
          <Button
            size="compact-xs"
            variant="light"
            style={{ flexShrink: 0 }}
            disabled={match.isPending}
            loading={match.isPending && match.variables?.remoteId === c.id}
            onClick={() => doMatch(c.id)}
          >
            <Trans>Use</Trans>
          </Button>
          <Anchor href={c.url} target="_blank" rel="noopener noreferrer" size="xs" lineClamp={1} style={{ minWidth: 0 }}>
            {c.title}
          </Anchor>
        </Group>
      ))}
      <Group
        component="form"
        gap={6}
        onSubmit={(e: FormEvent) => {
          e.preventDefault()
          if (manual.trim() && !match.isPending) doMatch(manual.trim())
        }}
      >
        <TextInput
          aria-label={t`Paste id or URL`}
          className="scrobble-review-input"
          size="xs"
          placeholder={t`Paste id or URL`}
          value={manual}
          onChange={(e) => setManual(e.currentTarget.value)}
        />
        <Button
          type="submit"
          size="compact-xs"
          variant="default"
          disabled={!manual.trim() || match.isPending}
          loading={match.isPending && match.variables?.remoteId === manual.trim()}
        >
          <Trans>Link</Trans>
        </Button>
        <Button
          size="compact-xs"
          variant="subtle"
          color="var(--neutral)"
          loading={ignore.isPending}
          onClick={() =>
            ignore.mutate(
              { kavitaSeriesId, service: service.service },
              { onSuccess: (r) => notify.ok(r.message) },
            )
          }
        >
          <Trans>Ignore</Trans>
        </Button>
      </Group>
    </Stack>
  )
}

export const SeriesScrobbleSection = memo(function SeriesScrobbleSection({ seriesId }: { seriesId: number }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { data } = useSeriesScrobble(seriesId)
  const syncNow = useScrobbleSyncNow()

  // Hide the section entirely when scrobbling isn't set up and there's nothing to show.
  if (!data || (!data.configured && !data.matched)) {
    return null
  }

  return (
    <>
      <SectionHeader
        icon={IconRefreshDot}
        title={t`Scrobbling`}
        action={
          <Button
            size="xs"
            variant="subtle"
            leftSection={<IconRefresh size={16} />}
            loading={syncNow.isPending}
            onClick={() =>
              syncNow.mutate(undefined, {
                onSuccess: (r) => notify.ok(r.message),
              })
            }
          >
            <Trans>Sync now</Trans>
          </Button>
        }
      />
      <div className="series-machine">
        {data.services.length === 0 ? (
          <EmptyState
            compact
            framed
            mood="asking"
            title={t`No tracker is connected.`}
            description={t`Connect one on the Scrobble page.`}
          />
        ) : (
          <Panel p={0} className="table-panel">
            <Table.ScrollContainer minWidth={560}>
              <Table className="panel-table ops-table scrobble-table">
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th><Trans>Tracker</Trans></Table.Th>
                    <Table.Th><Trans>Progress</Trans></Table.Th>
                    <Table.Th><Trans>State</Trans></Table.Th>
                    <Table.Th><Trans>Synced</Trans></Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {data.services.map((s) => (
                    <Table.Tr key={s.service}>
                      <Table.Td>
                        <Group gap={6} wrap="nowrap">
                          {s.connected ? (
                            <Tooltip label={t`Connected`}>
                              <StatusDot
                                tone={statusToken(trackerConnectionVisual(true, true).color)}
                                role="img"
                                aria-label={t`Connected`}
                                style={{ flexShrink: 0 }}
                              />
                            </Tooltip>
                          ) : (
                            <StatusDot
                              tone={statusToken(trackerConnectionVisual(false, false).color)}
                              aria-hidden
                              style={{ flexShrink: 0 }}
                            />
                          )}
                          <Text size="sm" fw={600}>
                            {s.label}
                          </Text>
                          {!s.connected && (
                            <Text size="xs" c="var(--ink-3)" style={{ whiteSpace: 'nowrap' }}>
                              <Trans>Not connected</Trans>
                            </Text>
                          )}
                          {s.url && (
                            <Anchor href={s.url} target="_blank" rel="noopener noreferrer" title={t`Open entry`} underline="hover">
                              <IconExternalLink size={13} />
                            </Anchor>
                          )}
                        </Group>
                      </Table.Td>

                      {/* Progress keeps its column on every row, so each state starts under State. */}
                      {(s.reviewReason || s.method === 'ignored') && (
                        <Table.Td>
                          <Text size="sm" className="tnum">
                            {progressLabel(s)}
                          </Text>
                        </Table.Td>
                      )}
                      {s.reviewReason ? (
                        <Table.Td colSpan={2}>
                          <Group gap={8} align="flex-start" wrap="wrap">
                            <StatusDot tone="warn">
                              <Trans>Needs review</Trans>
                            </StatusDot>
                            {data.kavitaSeriesId != null && (
                              <ReviewControls kavitaSeriesId={data.kavitaSeriesId} service={s} />
                            )}
                          </Group>
                        </Table.Td>
                      ) : s.method === 'ignored' ? (
                        <Table.Td colSpan={2}>
                          <StatusDot tone="neutral">
                            <Trans>Ignored</Trans>
                          </StatusDot>
                        </Table.Td>
                      ) : (
                        <>
                          <Table.Td>
                            <Text size="sm" className="tnum">
                              {progressLabel(s)}
                            </Text>
                          </Table.Td>
                          <Table.Td>
                            {s.error ? (
                              // The reason sits under the word, so touch and keyboard users read it too.
                              <Stack gap={2} maw={320}>
                                <StatusDot tone="danger">
                                  <Trans>Error</Trans>
                                </StatusDot>
                                <Text size="xs" c="var(--ink-3)" lineClamp={2} data-tip={s.error} style={{ overflowWrap: 'anywhere' }}>
                                  {s.error}
                                </Text>
                              </Stack>
                            ) : s.syncedAt ? (
                              (() => {
                                const visual = trackerStatusVisual(s.status ?? '')
                                return (
                                  <StatusDot tone={statusToken(visual.color)}>{renderLabel(visual.label)}</StatusDot>
                                )
                              })()
                            ) : (
                              <Text size="sm" c="var(--ink-3)">
                                <Trans>Not yet synced</Trans>
                              </Text>
                            )}
                          </Table.Td>
                          <Table.Td>
                            <Text size="sm" c="var(--ink-3)" className="tnum">
                              {s.syncedAt ? <TimeAgo value={s.syncedAt} /> : '-'}
                            </Text>
                          </Table.Td>
                        </>
                      )}
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          </Panel>
        )}
      </div>
    </>
  )
})
