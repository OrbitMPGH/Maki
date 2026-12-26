import { useMutation, useQueryClient, type QueryKey } from '@tanstack/react-query'
import { apiPut } from './apiHelpers'
import { api } from './client'

interface SettingsRecordOptions<T> {
  /** Show a patch in the cache the moment it is made, instead of when the PUT returns. */
  optimistic?: boolean
  /** How a patch lands on a record; a shallow spread unless a nested field needs its own merge. */
  merge?: (current: T, patch: Partial<T>) => T
  /** Mutation meta for the global error toast, such as `silentCodes`. */
  meta?: Record<string, unknown>
}

/**
 * Saves part of a settings record that several cards edit but the server takes as one PUT of the
 * whole thing. Saves to one record run one at a time, and each merges its patch over a fresh read
 * of the record when it runs, so no other card's save and nothing older this tab still holds is sent
 * back. Two browsers saving in the same instant can still overwrite each other. The server's answer
 * goes straight into the cache.
 */
export function useSaveSettingsRecord<T extends object>(
  queryKey: QueryKey,
  path: string,
  onSaved?: () => void,
  { optimistic = false, merge = (current, patch) => ({ ...current, ...patch }), meta }: SettingsRecordOptions<T> = {},
) {
  const queryClient = useQueryClient()
  const othersPending = () => queryClient.isMutating({ predicate: (m) => m.options.scope?.id === path }) > 1
  return useMutation({
    scope: { id: path },
    meta,
    mutationFn: async (patch: Partial<T>) => {
      const current = await api<T>(path)
      return apiPut<T>(path, merge(current, patch))
    },
    onMutate: optimistic
      ? async (patch) => {
          await queryClient.cancelQueries({ queryKey })
          const previous = queryClient.getQueryData<T>(queryKey)
          queryClient.setQueryData<T>(queryKey, (old) => (old ? merge(old, patch) : old))
          return { previous }
        }
      : undefined,
    onError: optimistic
      ? (_error, _patch, context) => {
          if (!othersPending() && context?.previous) queryClient.setQueryData(queryKey, context.previous)
        }
      : undefined,
    // After a failure whichever kind of save came last: the one before it may have left its value behind.
    onSettled: (_saved, error) => {
      if ((optimistic || error) && !othersPending()) void queryClient.invalidateQueries({ queryKey })
    },
    onSuccess: (saved, patch) => {
      // While later saves are queued the cache already shows their values, which this answer would undo.
      // So a form then only adds what it stored itself; a quick change is there already.
      if (!othersPending()) queryClient.setQueryData(queryKey, saved)
      else if (!optimistic) queryClient.setQueryData<T>(queryKey, (old) => (old ? merge(old, patch) : saved))
      onSaved?.()
    },
  })
}
