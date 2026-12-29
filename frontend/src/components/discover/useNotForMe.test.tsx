import { act, type ReactElement } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const toast = vi.hoisted(() => ({ show: vi.fn(), undo: vi.fn() }))
vi.mock('../../lib/toast', () => ({ notifications: toast }))

import { forgetAll, markOf } from '../../lib/reflow'
import { useNotForMe } from './feedbackActions'

const RAIL = ['discover-rails', 0]
const rail = () => client.getQueryData<{ items: { providerId: string }[] }[]>(RAIL)![0].items.map((i) => i.providerId)

const sent: { method: string; path: string; body: Record<string, unknown> }[] = []
let answers: ((body: Record<string, unknown>) => Response | Promise<Response>)[]
let revision: number | null
let root: Root
let client: QueryClient
let notForMe: ReturnType<typeof useNotForMe>
let mounted = false

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
const state = (at: number) => ({ mangaBakaId: 5, revision: at, sentiment: 'disliked', title: null, coverUrl: null })
const took = (at = 1) => () =>
  json({ changed: true, eventId: 40, state: state(at), queueEffect: 'suppressed', feedbackEffect: 'negative-taste', shortlistRemoved: false })
const refused = (status: number) => () => json({ error: 'No' }, status)

beforeEach(async () => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  sent.length = 0
  revision = null
  answers = [took()]
  toast.show.mockClear()
  toast.undo.mockClear()
  forgetAll()
  client = new QueryClient({ defaultOptions: { queries: { staleTime: Infinity, retry: false } } })
  client.setQueryData(RAIL, [{ items: [{ providerId: '4' }, { providerId: '5' }, { providerId: '6' }] }])
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: string | URL | Request, init?: RequestInit) => {
      const path = String(input instanceof Request ? input.url : input).replace(/^.*\/api\/v1/, '')
      if (path.includes('initialize.json')) return json({ apiRoot: '/api/v1' })
      const method = init?.method ?? 'GET'
      const body = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>
      sent.push({ method, path, body })
      if (method === 'GET') return revision === null ? json({ error: 'None' }, 404) : json(state(revision))
      return answers.shift()!(body)
    }),
  )
  function Card() {
    notForMe = useNotForMe()
    return null
  }
  root = createRoot(document.createElement('div'))
  await act(async () => root.render(<QueryClientProvider client={client}><Card /></QueryClientProvider>))
  mounted = true
})
async function unmount() {
  if (mounted) await act(async () => root.unmount())
  mounted = false
}
afterEach(async () => {
  await unmount()
  vi.unstubAllGlobals()
})

const press = () => notForMe({ id: 5, title: 'Salt', cover: '/salt.webp' })
const puts = () => sent.filter((s) => s.method === 'PUT').map((s) => s.body)

it('hides the title at once, and Undo asks for it back', async () => {
  press()
  press()
  expect(markOf('title:5')?.kind).toBe('leave')
  await vi.waitFor(() => expect(toast.undo).toHaveBeenCalledOnce())
  expect(rail()).toEqual(['4', '6'])
  expect(puts()).toEqual([expect.objectContaining({ action: 'dislike', expectedRevision: 0 })])
  const shown = toast.undo.mock.calls[0][0]
  expect(shown).toMatchObject({ name: 'Salt', cover: '/salt.webp', did: 'Hidden. Fewer like this', join: { action: 'feedback-dislike' } })
  expect([1, 3].map(shown.join.did)).toEqual(['1 hidden. Fewer like this', '3 hidden. Fewer like these'])

  answers = [took(2)]
  await shown.onUndo()
  expect(markOf('title:5')?.kind).toBe('return')
  expect(sent.at(-1)).toMatchObject({
    method: 'POST', path: '/recommendations/feedback/events/40/undo', body: { expectedRevision: 1 },
  })
})

it('gives Undo the shortlist entry back, on a second try as well', async () => {
  const entry = { providerId: '5', title: 'Salt', note: 'After the exams' }
  answers = [async () => json({ ...(await took()().json()), shortlistRemoved: true, shortlistEntries: [entry] })]
  press()
  await vi.waitFor(() => expect(toast.undo).toHaveBeenCalledOnce())
  const { onUndo } = toast.undo.mock.calls[0][0]

  answers = [took(2), refused(500)]
  await expect(onUndo()).rejects.toThrow()
  answers = [took(2), () => json(entry)]
  await onUndo()
  const undone = sent.filter((s) => s.path.endsWith('/undo')).map((s) => s.body.clientMutationId)
  expect(undone).toHaveLength(2)
  expect(undone[1]).toBe(undone[0])
  expect(sent.filter((s) => s.method !== 'GET').at(-1)!.body).toMatchObject({ note: 'After the exams' })
})

it('offers Undo for a title that was hidden before and only leaves the shortlist', async () => {
  const entry = { mangaBakaId: 5, title: 'Salt', note: 'After the exams' }
  answers = [async () => json({ ...(await took()().json()), changed: false, eventId: null, shortlistRemoved: true, shortlistEntries: [entry] }), () => json(entry)]
  press()
  await vi.waitFor(() => expect(toast.undo).toHaveBeenCalledOnce())
  expect(toast.show).not.toHaveBeenCalled()
  const shown = toast.undo.mock.calls[0][0]
  expect(shown.did).toBe('Left your shortlist')
  await shown.onUndo()
  expect(sent.at(-1)).toMatchObject({ method: 'POST', path: '/shortlist/5/restore', body: { note: 'After the exams' } })
  expect(sent.some((s) => s.path.endsWith('/undo'))).toBe(false)
})

it('sends again against the current revision after a conflict, and the title stays hidden', async () => {
  revision = 7
  const seen: string[][] = []
  answers = [refused(409), () => {
    seen.push(rail())
    return took(8)()
  }]
  press()
  await vi.waitFor(() => expect(toast.undo).toHaveBeenCalledOnce())
  const [first, second] = puts()
  expect(second).toMatchObject({ action: 'dislike', expectedRevision: 7 })
  expect(second.clientMutationId).not.toBe(first.clientMutationId)
  expect(seen).toEqual([['4', '6']])
  expect(toast.show).not.toHaveBeenCalled()
})

it('brings the title back when the server refuses, and Retry sends the same command', async () => {
  answers = [refused(500), took()]
  press()
  await vi.waitFor(() => expect(toast.show).toHaveBeenCalledOnce())
  expect(rail()).toEqual(['4', '5', '6'])
  expect(markOf('title:5')).toBeUndefined()
  expect(toast.undo).not.toHaveBeenCalled()

  const { children } = (toast.show.mock.calls[0][0].message as ReactElement<{ children: ReactElement<{ onClick: () => void }>[] }>).props
  children[1].props.onClick()
  await vi.waitFor(() => expect(toast.undo).toHaveBeenCalledOnce())
  const [first, second] = puts()
  expect(second.clientMutationId).toBe(first.clientMutationId)
  expect(rail()).toEqual(['4', '6'])
})

it('finishes after the card has gone', async () => {
  let arrive = (_: Response) => {}
  answers = [() => new Promise((done) => (arrive = done))]
  press()
  await vi.waitFor(() => expect(puts()).toHaveLength(1))
  await unmount()
  arrive(took()())
  await vi.waitFor(() => expect(toast.undo).toHaveBeenCalledOnce())
})

it('does nothing for an id that is no catalogue id', async () => {
  notForMe({ id: Number('activity-3'), title: 'Salt' })
  notForMe({ id: 0 })
  await new Promise((done) => setTimeout(done, 20))
  expect(sent).toEqual([])
})
