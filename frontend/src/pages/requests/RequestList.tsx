import { useEffect, useState, type ReactNode } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { Skeleton, Stack, Tabs } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { errorText } from '../../api/errorText'
import { seriesRequestsQuery, useSeriesRequests, type RequestFilter, type SeriesRequest } from '../../api/requests'
import { useAuth } from '../../auth/AuthProvider'
import { Callout } from '../../components/ui/Callout'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListError, StaleNote, listState } from '../../components/ui/ListState'
import { Panel } from '../../components/ui/Panel'
import { TabStage } from '../../components/ui/TabStage'

/** The three tabs and their requests, in every state a list can be in. */
export function RequestList({
  deciding,
  problem,
  renderRow,
}: {
  /** The list is somebody's work, so an empty one is good news. */
  deciding?: boolean
  /** What went wrong with the last action, or null. */
  problem: unknown
  renderRow: (request: SeriesRequest, showStatus: boolean) => ReactNode
}) {
  const { can } = useAuth()
  const { t } = useLingui()
  const [filter, setFilter] = useState<RequestFilter>('pending')
  const requestsQuery = useSeriesRequests(filter)
  const { data: requests, error, refetch } = requestsQuery
  const phase = listState(requestsQuery)
  // The tabs hold different requests, so holding this tab's rows during a switch would show the
  // wrong ones. Fetching the other two once this one lands makes the switch instant instead.
  const queryClient = useQueryClient()
  const landed = phase === 'ready' || phase === 'empty'
  useEffect(() => {
    if (!landed) return
    for (const other of ['pending', 'resolved', 'all'] as const) {
      if (other !== filter) void queryClient.prefetchQuery({ ...seriesRequestsQuery(other), staleTime: 30_000 })
    }
  }, [landed, filter, queryClient])

  return (
    <>
      <Tabs
        value={filter}
        onChange={(v) => v && setFilter(v as RequestFilter)}
        variant="unstyled"
        classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
      >
        <Tabs.List>
          <Tabs.Tab value="pending">
            <Trans>Pending</Trans>
          </Tabs.Tab>
          <Tabs.Tab value="resolved">
            <Trans>Resolved</Trans>
          </Tabs.Tab>
          <Tabs.Tab value="all">
            <Trans>All</Trans>
          </Tabs.Tab>
        </Tabs.List>
      </Tabs>

      {problem != null && (
        <Callout tone="danger" role="alert" mb="md">
          {errorText(problem)}
        </Callout>
      )}

      <TabStage value={filter}>
        <StaleNote query={requestsQuery} />
        {phase === 'pending' ? (
          <Stack gap="xs" aria-hidden>
            {[0, 1, 2].map((i) => (
              <Panel key={i} p="sm">
                <div className="series-line requests-row" data-size="lg">
                  <Skeleton w={48} h={72} radius="var(--radius-thumb)" />
                  <div className="series-line-text">
                    <Skeleton h={14} w="45%" />
                    <Skeleton h={12} w="65%" mt={10} />
                  </div>
                </div>
              </Panel>
            ))}
          </Stack>
        ) : phase === 'offline' ? (
          <EmptyState compact framed title={t`Not available offline`} />
        ) : phase === 'error' ? (
          <ListError title={t`Couldn't load requests`} error={error} onRetry={refetch} retrying={requestsQuery.isFetching} />
        ) : phase === 'empty' ? (
          <EmptyState
            compact
            framed
            mood={filter === 'pending' && deciding ? 'pleased' : 'asleep'}
            title={
              filter === 'pending'
                ? t`No pending requests`
                : filter === 'resolved'
                  ? t`No resolved requests`
                  : t`No requests yet`
            }
            actionLabel={can('AddSeries') ? undefined : t`Request series`}
            actionTo="/add"
          />
        ) : (
          <Stack gap="xs">
            {requests?.map((r) => renderRow(r, filter === 'all'))}
          </Stack>
        )}
      </TabStage>
    </>
  )
}
