import { api, apiDelete, apiPost, apiPut } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'
import { getPushSubscription, unsubscribePush } from '../lib/pwa/push'
import type { InboxEventType } from './inbox'

export interface PushPrefs { types: InboxEventType[] }
export interface PushSubscriptionBody { endpoint: string; keys: { p256dh: string; auth: string } }

export function toSubscriptionBody(subscription: PushSubscription): PushSubscriptionBody | null {
  const { endpoint, keys } = subscription.toJSON()
  return endpoint && keys?.p256dh && keys.auth ? { endpoint, keys: { p256dh: keys.p256dh, auth: keys.auth } } : null
}

export const pushPublicKeyQuery = {
  queryKey: ['push', 'public-key'],
  queryFn: () => api<{ publicKey: string }>('/push/public-key'),
  staleTime: Infinity,
} as const

export const usePushPrefs = (enabled = true) => useApiQuery<PushPrefs>(['push', 'prefs'], '/push/prefs', { enabled })

export const useSavePushPrefs = () =>
  useApiMutation((types: InboxEventType[]) => apiPut<PushPrefs>('/push/prefs', { types }), {
    setQuery: ['push', 'prefs'],
  })

export const useSubscribePush = () =>
  useApiMutation((body: PushSubscriptionBody) => apiPost<{ subscribed: boolean }>('/push/subscription', body))

export const useUnsubscribePush = () =>
  useApiMutation((endpoint: string) => apiDelete('/push/subscription', { endpoint }))

export const useSendPushTest = () =>
  useApiMutation(() => apiPost<{ sent: number; failed: number; error: string | null }>('/push/test'))

const syncedUsers = new Set<number>()

async function postThisDevice(): Promise<void> {
  const subscription = await getPushSubscription()
  const body = subscription && toSubscriptionBody(subscription)
  if (body) await apiPost<unknown>('/push/subscription', body)
}

export async function syncPushSubscription(userId: number): Promise<void> {
  if (syncedUsers.has(userId)) return
  syncedUsers.add(userId)
  try {
    await postThisDevice()
  } catch {
    syncedUsers.delete(userId)
  }
}

export async function repostPushSubscription(): Promise<void> {
  try {
    await postThisDevice()
  } catch {}
}

const DROP_TIMEOUT_MS = 4000

export async function dropPushSubscription(): Promise<void> {
  syncedUsers.clear()
  const drop = async () => {
    const endpoint = await unsubscribePush()
    if (endpoint) await apiDelete('/push/subscription', { endpoint })
  }
  try {
    await Promise.race([drop(), new Promise<void>((resolve) => setTimeout(resolve, DROP_TIMEOUT_MS))])
  } catch {}
}
