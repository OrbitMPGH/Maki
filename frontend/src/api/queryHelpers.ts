import {
  useMutation, useQuery, useQueryClient, type QueryClient, type QueryKey, type UseMutationOptions, type UseQueryOptions,
} from '@tanstack/react-query'
import { api, apiDelete, apiPost, apiPut } from './client'
import { optimisticMerge, optimisticSeries } from './optimistic'

type KeyLike = string | QueryKey
const asKey = (k: KeyLike): QueryKey => (typeof k === 'string' ? [k] : k)

export function invalidateAll(qc: QueryClient, keys: readonly KeyLike[]): void { for (const k of keys) void qc.invalidateQueries({ queryKey: asKey(k) }) }

export function useApiQuery<T>(queryKey: QueryKey, path: string, options?: Omit<UseQueryOptions<T>, 'queryKey' | 'queryFn'>) { return useQuery<T>({ queryKey, queryFn: () => api<T>(path), ...options }) }
type KeysOrFn<TData, TVars> = string | readonly KeyLike[] | ((data: TData, vars: TVars) => readonly KeyLike[])
export interface ApiMutationOptions<TData, TVars, TContext = unknown> extends Omit<UseMutationOptions<TData, Error, TVars, TContext>, 'mutationFn' | 'onSuccess'> {
  invalidate?: KeysOrFn<TData, TVars>; setQuery?: KeyLike | ((data: TData, vars: TVars) => KeyLike | null | undefined);
  onSuccess?: (data: TData, vars: TVars, qc: QueryClient) => void;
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
              if (key) qc.setQueryData(asKey(key), data)
            }
            if (invalidate) {
              const keys = typeof invalidate === 'function' ? invalidate(data, vars) : typeof invalidate === 'string' ? [invalidate] : invalidate
              invalidateAll(qc, keys)
            }
            onSuccess?.(data, vars, qc)
          }
        : undefined,
  })
}

type OptimisticMutationOptions<TData, TVars> = Omit<ApiMutationOptions<TData, TVars, { previous: [QueryKey, unknown][] }>, 'onMutate' | 'onError' | 'onSettled'>

export function useOptimisticMutation<TData, TVars, TCache extends object>(
  mutationFn: (vars: TVars) => Promise<TData>,
  queryKey: QueryKey,
  toPatch: (vars: TVars) => Partial<TCache>,
  { seededBySave, ...opts }: OptimisticMutationOptions<TData, TVars> & { seededBySave?: boolean } = {},
) { const qc = useQueryClient(); return useApiMutation(mutationFn, { ...optimisticMerge<TVars, TCache>(qc, queryKey, toPatch, { seededBySave }), ...opts }) }

export function useSeriesMutation<TData, TVars extends { seriesId: number }, TSeries extends { id: number }>(
  mutationFn: (vars: TVars) => Promise<TData>,
  toPatch: (vars: TVars) => Partial<TSeries>,
  opts: OptimisticMutationOptions<TData, TVars> = {},
) { const qc = useQueryClient(); return useApiMutation(mutationFn, { ...optimisticSeries<TVars, TSeries>(qc, toPatch), ...opts }) }

export const qHook = <T>(key: KeyLike, path: string, opts?: Omit<UseQueryOptions<T>, 'queryKey' | 'queryFn'>) =>
  () => useApiQuery<T>(asKey(key), path, opts)

export const qEn = <T>(key: KeyLike, path: string, opts?: Omit<UseQueryOptions<T>, 'queryKey' | 'queryFn'>) =>
  (enabled = true) => useApiQuery<T>(asKey(key), path, { ...opts, enabled })

export const mHook = <TData = void, TVars = void>(fn: (vars: TVars) => Promise<TData>, opts?: ApiMutationOptions<TData, TVars>) =>
  () => useApiMutation(fn, opts)

export const postHook = <TData = void, TVars = void>(
  path: string | ((vars: TVars) => string),
  opts?: ApiMutationOptions<TData, TVars>,
) => () => useApiMutation<TData, TVars>((v) => (typeof path === 'function' ? apiPost<TData>(path(v)) : apiPost<TData>(path, v === undefined ? undefined : v)), opts)

export const putHook = <TData = void, TVars = void>(
  path: string | ((vars: TVars) => string),
  opts?: ApiMutationOptions<TData, TVars>,
) => () => useApiMutation<TData, TVars>((v) => (typeof path === 'function' ? apiPut<TData>(path(v)) : apiPut<TData>(path, v === undefined ? undefined : v)), opts)

export const delHook = <TData = void, TVars = void>(
  path: string | ((vars: TVars) => string),
  opts?: ApiMutationOptions<TData, TVars>,
) => () => useApiMutation<TData, TVars>((v) => (typeof path === 'function' ? apiDelete<TData>(path(v)) : apiDelete<TData>(path)), opts)

export function settingsPair<T extends object, TVars = T>(
  name: string,
  opts?: OptimisticMutationOptions<T, TVars> & {
    seededBySave?: boolean
    toPatch?: (vars: TVars) => Partial<T>
    toBody?: (vars: TVars) => unknown
    queryOpts?: Omit<UseQueryOptions<T>, 'queryKey' | 'queryFn'>
  },
) {
  const key = ['settings', name] as const
  const path = `/settings/${name}`
  const { queryOpts, toPatch, toBody, seededBySave, ...mutOpts } = opts ?? {}
  return [
    () => useApiQuery<T>(key, path, queryOpts),
    () => useOptimisticMutation<T, TVars, T>(
      (v) => apiPut<T>(path, toBody ? toBody(v) : v),
      key,
      toPatch ?? ((v) => v as unknown as Partial<T>),
      seededBySave ? { seededBySave, setQuery: key, ...mutOpts } : mutOpts,
    ),
  ] as const
}
