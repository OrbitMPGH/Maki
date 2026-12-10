import type { ReactNode } from 'react'
import { Button, Skeleton, Stack } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { isOfflineUnavailable } from '../../api/client'
import { errorText } from '../../api/errorText'
import { Callout } from './Callout'
import { EmptyState } from './EmptyState'
import { Note } from './Note'
import { markShownInline } from '../../lib/inlineErrors'

/** What a list can show, in the order it is checked. */
export type ListPhase = 'pending' | 'offline' | 'error' | 'empty' | 'ready'

/** The parts of a TanStack query result a list needs. */
export interface ListQuery {
  data: unknown
  isError?: boolean
  error?: unknown
  refetch?: () => unknown
  /** Shows Retry as busy while the refetch it started runs; the query stays in error until then. */
  isFetching?: boolean
}

/**
 * Where a list stands: no data yet is pending (or offline, or failed), data with no rows is empty.
 * `count` is the number of rows the list will draw, when that is not the length of `data` itself
 * (filtered rows, or an object holding the list). Use it to blank counts while pending.
 */
export function listState(query: ListQuery, count?: number): ListPhase {
  if (query.data === undefined) {
    if (query.isError) return isOfflineUnavailable(query.error) ? 'offline' : 'error'
    return 'pending'
  }
  const rows = count ?? (Array.isArray(query.data) ? query.data.length : 1)
  return rows === 0 ? 'empty' : 'ready'
}

/**
 * The failed state of a list: what could not load, the reason, and Retry. It replaces the list
 * only; the section header or modal frame around it stays.
 */
export function ListError({
  title,
  error,
  onRetry,
  retrying,
}: {
  title: string
  error?: unknown
  onRetry?: () => unknown
  retrying?: boolean
}) {
  markShownInline(error)
  return (
    <Callout
      tone="danger"
      role="alert"
      title={title}
      actions={
        onRetry && (
          <Button size="xs" variant="default" loading={retrying} onClick={() => void onRetry()}>
            <Trans>Retry</Trans>
          </Button>
        )
      }
    >
      {errorText(error)}
    </Callout>
  )
}

/** Row-height bars for a plain list while it loads. */
export function SkeletonRows({ rows = 3, height = 40, gap = 8 }: { rows?: number; height?: number; gap?: number }) {
  return (
    <Stack gap={gap} aria-hidden>
      {Array.from({ length: rows }, (_, i) => (
        <Skeleton key={i} h={height} radius="sm" />
      ))}
    </Stack>
  )
}

/**
 * One state grammar for a list fed by a query: skeleton while pending, a danger Callout with Retry
 * when it failed, `empty` only once it resolved with no rows, otherwise the rows. A refetch that
 * fails with rows on screen keeps the rows and adds a warn Note with Retry above them. The skeleton
 * waits out a fast load before it fades in, so a warm cache never flashes it.
 */
export function ListState({
  query,
  count,
  skeleton,
  errorTitle,
  empty,
  offline,
  children,
}: {
  query: ListQuery
  count?: number
  /** The loaded geometry: TableSkeleton, RailSkeleton, SkeletonRows. */
  skeleton: ReactNode
  /** What could not be loaded, as a statement ("Couldn't load your rules"). */
  errorTitle: string
  /** Usually EmptyState compact with a mood. */
  empty: ReactNode
  /** Replaces the default offline state (EmptyState compact framed, no mood). */
  offline?: ReactNode
  children: ReactNode
}) {
  const { t } = useLingui()
  const phase = listState(query, count)
  if (phase === 'pending') {
    return (
      <div className="delayed-fallback" aria-busy>
        {skeleton}
      </div>
    )
  }
  if (phase === 'offline') return offline ?? <EmptyState compact framed title={t`Not available offline`} />
  if (phase === 'error') {
    return <ListError title={errorTitle} error={query.error} onRetry={query.refetch} retrying={query.isFetching} />
  }
  return (
    <>
      <StaleNote query={query} />
      {phase === 'empty' ? empty : children}
    </>
  )
}

/**
 * The warn Note for a refetch that failed while earlier data (rows, or a cached empty result) is
 * still on screen. Renders nothing unless the query has data and an error that is not offline.
 */
export function StaleNote({ query }: { query: ListQuery }) {
  if (query.data === undefined || !query.isError || isOfflineUnavailable(query.error)) return null
  return (
    <Note
      role="alert"
      mb
      action={
        query.refetch && (
          <Button size="xs" variant="subtle" loading={query.isFetching} onClick={() => void query.refetch?.()}>
            <Trans>Retry</Trans>
          </Button>
        )
      }
    >
      <Trans>Couldn't refresh this list. Showing what was loaded before.</Trans>
    </Note>
  )
}
