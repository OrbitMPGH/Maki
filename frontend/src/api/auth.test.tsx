import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'
import { AuthProvider } from '../auth/AuthProvider'
import { ACCOUNT_KEYS } from '../lib/pageState'
import { notifications } from '../lib/toast'
import { dropAccountData, ME_QUERY_KEY, type Me } from './auth'

const person = (id: number) => ({ id, userName: `user${id}`, permissionNames: [] }) as unknown as Me
afterEach(() => vi.restoreAllMocks())

it('takes the messages of the old account off the screen with its data', () => {
  const clean = vi.spyOn(notifications, 'clean')
  const client = new QueryClient()
  client.setQueryData(['series'], [1])
  dropAccountData(client)
  expect(clean).toHaveBeenCalled()
  expect(client.getQueryData(['series'])).toBeUndefined()
})

it('follows another tab that signed in as somebody else', async () => {
  vi.spyOn(window, 'fetch').mockImplementation(async (input) =>
    Response.json(String(input instanceof Request ? input.url : input).includes('/auth/me') ? person(2) : { setupNeeded: false }),
  )
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
  client.setQueryData(ME_QUERY_KEY, person(1))
  client.setQueryData(['series'], [1])
  const root = createRoot(document.createElement('div'))
  await act(async () =>
    root.render(
      <QueryClientProvider client={client}>
        <AuthProvider>{null}</AuthProvider>
      </QueryClientProvider>,
    ),
  )
  expect(client.getQueryData<Me>(ME_QUERY_KEY)!.id).toBe(1)
  await act(async () => window.dispatchEvent(new StorageEvent('storage', { key: ACCOUNT_KEYS[1] })))
  await vi.waitFor(() => expect(client.getQueryData<Me>(ME_QUERY_KEY)!.id).toBe(2))
  expect(client.getQueryData(['series'])).toBeUndefined()
  await act(async () => root.unmount())
})
