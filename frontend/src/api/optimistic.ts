import type { QueryClient, QueryKey } from '@tanstack/react-query'

export interface OptimisticPatch {
  key: QueryKey
  update: (old: never) => unknown
  refetchOnSuccess?: boolean
}

const inFlight = new Map<string, number>()
const flightKey = (key: QueryKey) => JSON.stringify(key)
const skippedRollback = new Set<string>()

type Snapshot = { previous: [QueryKey, unknown][] }

export function optimistic<TVars>(qc: QueryClient, patches: (vars: TVars) => OptimisticPatch[]) {
  return {
    onMutate: async (vars: TVars): Promise<Snapshot> => {
      const list = patches(vars)
      for (const p of list) inFlight.set(flightKey(p.key), (inFlight.get(flightKey(p.key)) ?? 0) + 1)
      await Promise.all(list.map((p) => qc.cancelQueries({ queryKey: p.key, exact: true })))
      const previous = list.map((p): [QueryKey, unknown] => [p.key, qc.getQueryData(p.key)])
      for (const p of list) qc.setQueryData(p.key, (old: unknown) => (old === undefined ? old : p.update(old as never)))
      return { previous }
    },
    onError: (_err: unknown, _vars: TVars, snapshot: Snapshot | undefined) => {
      for (const [key, data] of snapshot?.previous ?? []) {
        if ((inFlight.get(flightKey(key)) ?? 0) > 1) {
          skippedRollback.add(flightKey(key))
          continue
        }
        qc.setQueryData(key, data)
      }
    },
    onSettled: (_data: unknown, err: unknown, vars: TVars) => {
      for (const p of patches(vars)) {
        const k = flightKey(p.key)
        const left = (inFlight.get(k) ?? 1) - 1
        if (left > 0) inFlight.set(k, left)
        else inFlight.delete(k)
        if (left > 0) continue
        const skipped = skippedRollback.delete(k)
        if (err || skipped || p.refetchOnSuccess !== false) void qc.invalidateQueries({ queryKey: p.key, exact: true })
      }
    },
  }
}

export function optimisticMerge<TVars, TData extends object>(
  qc: QueryClient,
  key: QueryKey,
  toPatch: (vars: TVars) => Partial<TData>,
  { seededBySave = false }: { seededBySave?: boolean } = {},
) {
  return optimistic<TVars>(qc, (vars) => [
    { key, refetchOnSuccess: !seededBySave, update: (old: TData) => ({ ...old, ...toPatch(vars) }) },
  ])
}

export function optimisticSeries<TVars extends { seriesId: number }, TSeries extends { id: number }>(
  qc: QueryClient,
  toPatch: (vars: TVars) => Partial<TSeries>,
) {
  return optimistic<TVars>(qc, (vars) => {
    const patch = toPatch(vars)
    return [
      { key: ['series', vars.seriesId], update: (old: TSeries) => ({ ...old, ...patch }) },
      { key: ['series'], refetchOnSuccess: false, update: (old: TSeries[]) => old.map((s) => (s.id === vars.seriesId ? { ...s, ...patch } : s)) },
    ]
  })
}
