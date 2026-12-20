import { XsBtn } from '@/components/ui/Text'
import type { ReactNode } from 'react'
import { Button, Skeleton, Stack } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { isOfflineUnavailable } from '@/api/client'
import { errorText } from '@/api/errorText'
import { Callout } from './Callout'
import { EmptyState } from './EmptyState'
import { Note } from './Note'
import { useShownInline } from '@/lib/inlineErrors'

export type ListPhase = 'pending' | 'offline' | 'error' | 'empty' | 'ready'
export interface ListQuery { data: unknown; isError?: boolean; error?: unknown; refetch?: () => unknown; isFetching?: boolean }

export function listState(query: ListQuery, count?: number): ListPhase {
  if (query.data === undefined) {
    if (query.isError) return isOfflineUnavailable(query.error) ? 'offline' : 'error'
    return 'pending'
  }
  const rows = count ?? (Array.isArray(query.data) ? query.data.length : 1)
  return rows === 0 ? 'empty' : 'ready'
}

export function ListError({ title, error, onRetry, retrying }:  { title: string; error?: unknown; onRetry?: () => unknown; retrying?: boolean }) {
  useShownInline(error)
  return (
    <Callout
      tone="danger" role="alert" title={title}
      actions={ onRetry && (<XsBtn loading={retrying} onClick={() => void onRetry()}><Trans>Retry</Trans></XsBtn>) }
    >
      {errorText(error)}
    </Callout>
  )
}

export function SkeletonRows({ rows = 3, height = 40, gap = 8 }: { rows?: number; height?: number; gap?: number }) {
  return <Stack gap={gap} aria-hidden> {Array.from({ length: rows }, (_, i) => (<Skeleton key={i} h={height} radius="sm" />))} </Stack>
}

export function ListState({ query, count, skeleton, errorTitle, empty, offline, children }:  { query: ListQuery; count?: number; skeleton: ReactNode; errorTitle: string; empty: ReactNode; offline?: ReactNode; children: ReactNode }) {
  const { t } = useLingui()
  const phase = listState(query, count)
  if (phase === 'pending') { return <div className="delayed-fallback" aria-busy> {skeleton} </div> }
  if (phase === 'offline') return offline ?? <EmptyState compact framed title={t`Not available offline`} />
  if (phase === 'error') { return <ListError title={errorTitle} error={query.error} onRetry={query.refetch} retrying={query.isFetching} /> }
  return <> <StaleNote query={query} /> {phase === 'empty' ? empty : children} </>
}

export function StaleNote({ query }: { query: ListQuery }) {
  if (query.data === undefined || !query.isError || isOfflineUnavailable(query.error)) return null
  return (
    <Note
      role="alert" mb
      action={ query.refetch && (<Button size="xs" variant="subtle" loading={query.isFetching} onClick={() => void query.refetch?.()}><Trans>Retry</Trans></Button>) }
    >
      <Trans>Couldn't refresh this list. Showing what was loaded before.</Trans>
    </Note>
  )
}
