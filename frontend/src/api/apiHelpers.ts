import {
  useMutation,
  useQuery,
  useQueryClient,
  type QueryClient,
  type QueryKey,
  type UseMutationOptions,
  type UseQueryOptions,
} from '@tanstack/react-query'
import { api, ApiError } from './client'

/** `api` with a method and, when one is given, a JSON body. */
const send =
  (method: string) =>
  <T>(path: string, body?: unknown): Promise<T> =>
    api<T>(path, { method, body: JSON.stringify(body) })

export const apiPost = send('POST')
export const apiPut = send('PUT')
export const apiPatch = send('PATCH')
export const apiDelete = send('DELETE')

/** A PUT that still goes out when the page closes under it. */
export const apiPutKeepalive = <T>(path: string, body?: unknown): Promise<T> =>
  api<T>(path, { method: 'PUT', body: JSON.stringify(body), keepalive: true })

/**
 * `api` for an endpoint behind the server's `SlowJson`. Once such an answer has started its status is 200
 * whatever happens, so a later failure comes as the usual error body with the real `status` in it.
 */
export async function apiSlow<T>(path: string): Promise<T> {
  const answer = await api<T | { status: number; error: string; code: string | null }>(path)
  if (answer && typeof answer === 'object' && 'status' in answer && 'error' in answer) {
    throw new ApiError(answer.status, answer.error, answer.code)
  }
  return answer as T
}

/** Query keys to refetch. A bare string is the one-part key: `'series'` is `['series']`. */
type Keys = readonly (string | QueryKey)[]

/** Marks every query under these keys stale without waiting for the refetches. */
export function invalidateKeys(queryClient: QueryClient, keys: Keys): void {
  for (const key of keys) {
    void queryClient.invalidateQueries({ queryKey: typeof key === 'string' ? [key] : key })
  }
}

/** `useQuery` for a plain GET. One that reshapes the answer with `select` uses `useQuery` itself. */
export function useApiQuery<T>(
  queryKey: QueryKey,
  path: string,
  options?: Omit<UseQueryOptions<T>, 'queryKey' | 'queryFn' | 'select'>,
) {
  return useQuery<T>({ ...options, queryKey, queryFn: () => api<T>(path) })
}

/**
 * `useMutation` that invalidates queries when it succeeds. The mutation settles without waiting for
 * their refetches; one that has to wait returns the promise from `onSuccess` on `useMutation` itself.
 */
export function useApiMutation<TData = unknown, TVars = void, TContext = unknown>(
  mutationFn: (vars: TVars) => Promise<TData>,
  {
    invalidates,
    ...options
  }: Omit<UseMutationOptions<TData, Error, TVars, TContext>, 'mutationFn' | 'onSuccess'> & {
    invalidates: Keys | ((data: TData, vars: TVars) => Keys)
  },
) {
  const queryClient = useQueryClient()
  return useMutation({
    ...options,
    mutationFn,
    onSuccess: (data, vars) =>
      invalidateKeys(queryClient, typeof invalidates === 'function' ? invalidates(data, vars) : invalidates),
  })
}
