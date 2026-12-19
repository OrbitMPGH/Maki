import type { QueryClient } from '@tanstack/react-query'
import { api } from './client'
import { SERIES_LOOKUP_KEY, type SeriesLookupRow } from './seriesLookup'
import type { SeriesDto } from './types'

const LIST_KEY = ['series'] as const
const MAX_PATCH = 50
const FULL_EVERY_MS = 30_000

export function createSeriesListRefresher(qc: QueryClient) {
  const pending = new Set<number>()
  const written = new Map<number, number>()
  let seq = 0
  return {
    mark: (seriesId: number) => void pending.add(seriesId),
    flush() {
      const ids = [...pending]
      pending.clear()
      if (ids.length === 0) return
      for (const id of ids) void qc.invalidateQueries({ queryKey: ['series', id] })
      const lookup = qc.getQueryData<SeriesLookupRow[]>(SERIES_LOOKUP_KEY)
      if (lookup && ids.some((id) => !lookup.some((row) => row.id === id))) {
        void qc.invalidateQueries({ queryKey: SERIES_LOOKUP_KEY })
      }
      void patchList(qc, ids, ++seq, written)
    },
  }
}

async function patchList(qc: QueryClient, ids: number[], mine: number, written: Map<number, number>) {
  const query = qc.getQueryCache().find<SeriesDto[]>({ queryKey: LIST_KEY, exact: true })
  const refetchAll = () => void qc.invalidateQueries({ queryKey: LIST_KEY, exact: true })
  if (
    !query?.state.data ||
    query.getObserversCount() === 0 ||
    query.state.fetchStatus === 'fetching' ||
    ids.length > MAX_PATCH ||
    Date.now() - query.state.dataUpdatedAt >= FULL_EVERY_MS
  ) {
    return refetchAll()
  }

  const startedFrom = query.state.dataUpdatedAt
  let rows: SeriesDto[]
  try {
    rows = await api<SeriesDto[]>(`/series/summary?${ids.map((id) => `ids=${id}`).join('&')}`)
  } catch {
    return refetchAll()
  }
  const now = qc.getQueryState(LIST_KEY)
  if (now?.dataUpdatedAt !== startedFrom || now.fetchStatus === 'fetching') return refetchAll()
  const ours = ids.filter((id) => (written.get(id) ?? 0) < mine)
  for (const id of ours) written.set(id, mine)
  // Keep updatedAt of the last full fetch so FULL_EVERY_MS and staleTime measure from it.
  qc.setQueryData<SeriesDto[]>(
    LIST_KEY,
    (list) => list && mergeRows(list, ours, rows.filter((row) => ours.includes(row.id))),
    { updatedAt: startedFrom },
  )
}

export function mergeRows(list: SeriesDto[], ids: number[], rows: SeriesDto[]): SeriesDto[] {
  const fresh = new Map(rows.map((row) => [row.id, row]))
  const asked = new Set(ids)
  const next: SeriesDto[] = []
  for (const s of list) {
    if (!asked.has(s.id)) next.push(s)
    else {
      const row = fresh.get(s.id)
      if (row) next.push(row)
      fresh.delete(s.id)
    }
  }
  for (const row of fresh.values()) {
    const at = next.findIndex((s) => s.sortTitle > row.sortTitle)
    next.splice(at === -1 ? next.length : at, 0, row)
  }
  return next
}
