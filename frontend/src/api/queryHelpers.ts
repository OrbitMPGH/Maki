import {
  useMutation,
  useQuery,
  useQueryClient,
  type QueryClient,
  type QueryKey,
  type UseMutationOptions,
  type UseQueryOptions,
} from '@tanstack/react-query'
import { api } from './client'
import { optimisticMerge, optimisticSeries } from './optimistic'

export function invalidateAll(qc: QueryClient, keys: readonly QueryKey[]): void {
  for (const queryKey of keys) void qc.invalidateQueries({ queryKey })
}

export function useApiQuery<T>(
  queryKey: QueryKey,
  path: string,
  options?: Omit<UseQueryOptions<T>, 'queryKey' | 'queryFn'>,
) {
  return useQuery<T>({ queryKey, queryFn: () => api<T>(path), ...options })
}

type KeysOrFn<TData, TVars> = readonly QueryKey[] | ((data: TData, vars: TVars) => readonly QueryKey[])

export interface ApiMutationOptions<TData, TVars, TContext = unknown>
  extends Omit<UseMutationOptions<TData, Error, TVars, TContext>, 'mutationFn' | 'onSuccess'> {
  invalidate?: KeysOrFn<TData, TVars>
  setQuery?: QueryKey | ((data: TData, vars: TVars) => QueryKey | null | undefined)
  onSuccess?: (data: TData, vars: TVars, qc: QueryClient) => void
}

export function useApiMutation<TData = void, TVars = void, TContext = unknown>(
  mutationFn: (vars: TVars) => Promise<TData>,
  { invalidate, setQuery, onSuccess, ...rest }: ApiMutationOptions<TData, TVars, TContext> = {},
) {
  const qc = useQueryClient()
  return useMutation<TData, Error, TVars, TContext>({
    mutationFn,
    ...rest,
    onSuccess:
      invalidate || setQuery || onSuccess
        ? (data, vars) => {
            if (setQuery) {
              const key = typeof setQuery === 'function' ? setQuery(data, vars) : setQuery
              if (key) qc.setQueryData(key, data)
            }
            if (invalidate) invalidateAll(qc, typeof invalidate === 'function' ? invalidate(data, vars) : invalidate)
            onSuccess?.(data, vars, qc)
          }
        : undefined,
  })
}

export function useOptimisticMutation<TData, TVars, TCache extends object>(
  mutationFn: (vars: TVars) => Promise<TData>,
  queryKey: QueryKey,
  toPatch: (vars: TVars) => Partial<TCache>,
  { seededBySave, ...opts }: ApiMutationOptions<TData, TVars, { previous: [QueryKey, unknown][] }> & { seededBySave?: boolean } = {},
) {
  const qc = useQueryClient()
  return useApiMutation(mutationFn, {
    ...optimisticMerge<TVars, TCache>(qc, queryKey, toPatch, { seededBySave }),
    ...opts,
  })
}

export function useSeriesMutation<TData, TVars extends { seriesId: number }, TSeries extends { id: number }>(
  mutationFn: (vars: TVars) => Promise<TData>,
  toPatch: (vars: TVars) => Partial<TSeries>,
  opts: ApiMutationOptions<TData, TVars, { previous: [QueryKey, unknown][] }> = {},
) {
  const qc = useQueryClient()
  return useApiMutation(mutationFn, {
    ...optimisticSeries<TVars, TSeries>(qc, toPatch),
    ...opts,
  })
}
