import { Button, Group, Skeleton, Stack, Text } from '@mantine/core'
import { useState } from 'react'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { useHealthAction, useHealthData, type HealthOperation, type OperationGroup as OperationGroupData } from '../../api/health'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListState, type ListQuery } from '../../components/ui/ListState'
import { Panel } from '../../components/ui/Panel'
import { MonoValue } from '../../components/ui/MonoValue'
import { SeriesLine } from '../../components/ui/SeriesLine'
import { TableSkeleton } from '../../components/ui/TableSkeleton'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { FINISHED_STATES } from './shared'
import { ListPager, Status } from './parts'

/** Replacements and deletions, and how they ended. */
export function RepairsTab({ operations, page, setPage, onReview }: {
  operations: ListQuery & { data: { items: OperationGroupData[]; total: number } | undefined; isPlaceholderData: boolean }
  page: number
  setPage: (page: number) => void
  onReview: (id: number) => void
}) {
  const { t } = useLingui()
  return (
    <Stack
      className="filter-results"
      data-stale={operations.isPlaceholderData || undefined}
      aria-busy={operations.isPlaceholderData || undefined}
    >
      <ListState
        query={operations}
        count={operations.data?.items.length}
        skeleton={<TableSkeleton columns={3} />}
        errorTitle={t`Couldn't load the repairs`}
        empty={
          <EmptyState
            compact
            framed
            mood="asleep"
            title={t`No repairs or deletions requested`}
            description={t`Repairs and deletions you start on the Files tab show here.`}
          />
        }
      >
        {operations.data?.items.map((group) => (
          <OperationGroup key={group.key} group={group} onReview={onReview} />
        ))}
      </ListState>
      <ListPager page={page} onChange={setPage} total={operations.data?.total} />
    </Stack>
  )
}

/** The most rows HealthController serves for one group. */
const GROUP_ROWS_MAX = 500

/**
 * Operations of one kind that ended the same way, grouped by the server so the count is the whole
 * group, not what fits on a page. A bulk delete the filesystem refused reads as the single
 * problem it is. The newest rows come with the group; Show all loads the rest.
 */
function OperationGroup({ group, onReview }: { group: OperationGroupData; onReview: (id: number) => void }) {
  const [expanded, setExpanded] = useState(false)
  const all = useHealthData<{ items: HealthOperation[]; total: number }>(
    `/operations/group?key=${encodeURIComponent(group.key)}&take=${Math.min(group.count, GROUP_ROWS_MAX)}`,
    expanded,
  )
  const dismiss = useHealthAction()
  const count = group.count
  const max = GROUP_ROWS_MAX
  const shown = expanded && all.data ? all.data.items : group.rows
  const finished = FINISHED_STATES.includes(group.status)
  return (
    <Panel p={0} className="health-op-group">
      <div className="health-op-head">
        <Group justify="space-between" wrap="nowrap">
          <Group gap="sm">
            <Text fw={600}>
              {group.kind === 'delete' ? (
                count === 1 ? (
                  <Trans>Deletion</Trans>
                ) : (
                  <Plural value={count} one="# deletion" other="# deletions" />
                )
              ) : count === 1 ? (
                <Trans>Replacement</Trans>
              ) : (
                <Plural value={count} one="# replacement" other="# replacements" />
              )}
            </Text>
            <Status value={group.status} />
          </Group>
          {finished && (
            <Button
              size="compact-sm"
              variant="subtle"
              color="var(--neutral)"
              loading={dismiss.isPending}
              onClick={() => dismiss.mutate({ path: '/operations/group/dismiss', body: { key: group.key } })}
            >
              {count === 1 ? <Trans>Dismiss</Trans> : <Trans>Dismiss all</Trans>}
            </Button>
          )}
        </Group>
        {group.error && (
          <Text size="sm" c="var(--ink-3)">
            {group.error}
          </Text>
        )}
        {dismiss.error && (
          <Text size="sm" c="var(--danger)">
            {dismiss.error.message}
          </Text>
        )}
      </div>
      <ul className="health-op-rows">
        {shown.map((op) => {
          const fileName = op.relativePath?.split(/[\\/]/).at(-1) ?? null
          return (
            <li key={op.id} className="health-op-row">
              <SeriesLine
                seriesId={op.seriesId}
                title={op.seriesTitle ?? fileName ?? `#${op.fileId}`}
                coverUrl={op.coverUrl ?? null}
                meta={[
                  op.seriesTitle && fileName && op.relativePath ? (
                    <MonoValue key="file" value={fileName} full={op.relativePath} focusable={false} fz="var(--type-meta)" c="var(--ink-3)" />
                  ) : null,
                ]}
              />
              <Text size="xs" c="var(--ink-3)" className="health-op-when">
                <TimeAgo value={op.createdAt} />
              </Text>
              <Button size="compact-sm" variant="default" onClick={() => onReview(op.id)}>
                {op.status === 'review' ? <Trans>Review</Trans> : <Trans>Details</Trans>}
              </Button>
            </li>
          )
        })}
      </ul>
      {count > group.rows.length && (
        <div className="health-op-more">
          <Button size="compact-sm" variant="subtle" color="var(--neutral)" onClick={() => setExpanded((e) => !e)}>
            {expanded ? (
              <Trans>Show fewer</Trans>
            ) : count > GROUP_ROWS_MAX ? (
              <Trans>
                Show newest {max} of {count}
              </Trans>
            ) : (
              <Plural value={count} one="Show all # operation" other="Show all # operations" />
            )}
          </Button>
          {expanded && all.isFetching && !all.data && <Skeleton h={10} w={56} ml="sm" display="inline-block" aria-hidden />}
          {expanded && all.error && (
            <Text size="sm" c="var(--danger)" mt="xs">
              {all.error.message}
            </Text>
          )}
        </div>
      )}
    </Panel>
  )
}
