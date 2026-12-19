import { useMutation, useQueryClient, type QueryKey } from '@tanstack/react-query'
import { api, apiPut } from './client'

interface SettingsRecordOptions<T> {
  optimistic?: boolean
  merge?: (current: T, patch: Partial<T>) => T
  meta?: Record<string, unknown>
}

export function useSaveSettingsRecord<T extends object>(
  queryKey: QueryKey,
  path: string,
  onSaved?: () => void,
  { optimistic = false, merge = (current, patch) => ({ ...current, ...patch }), meta }: SettingsRecordOptions<T> = {},
) {
  const qc = useQueryClient()
  const othersPending = () => qc.isMutating({ predicate: (m) => m.options.scope?.id === path }) > 1
  return useMutation({
    scope: { id: path },
    meta,
    mutationFn: async (patch: Partial<T>) => apiPut<T>(path, merge(await api<T>(path), patch)),
    onMutate: optimistic
      ? async (patch) => {
          await qc.cancelQueries({ queryKey })
          const previous = qc.getQueryData<T>(queryKey)
          qc.setQueryData<T>(queryKey, (old) => (old ? merge(old, patch) : old))
          return { previous }
        }
      : undefined,
    onError: optimistic
      ? (_error, _patch, ctx) => { if (!othersPending() && ctx?.previous) qc.setQueryData(queryKey, ctx.previous) }
      : undefined,
    onSettled: optimistic
      ? () => { if (!othersPending()) void qc.invalidateQueries({ queryKey }) }
      : undefined,
    onSuccess: (saved) => {
      if (!optimistic || !othersPending()) qc.setQueryData(queryKey, saved)
      onSaved?.()
    },
  })
}
