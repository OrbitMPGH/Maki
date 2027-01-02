import { act, Activity } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, useLocation } from 'react-router-dom'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

vi.mock('../../auth/AuthProvider', () => ({ AuthProvider: () => null, useAuth: () => ({ can: () => true }) }))

import { useOpenNextChapter } from './useOpenNextChapter'

let answers: Record<number, (status: number, body: unknown) => void>
let list: ReturnType<typeof useOpenNextChapter>
let at: string
let root: Root

const settle = () => act(() => new Promise((resolve) => setTimeout(resolve, 5)))
const answer = async (seriesId: number, status: number, body: unknown) => {
  answers[seriesId](status, body)
  await settle()
}

beforeEach(async () => {
  answers = {}
  vi.stubGlobal('fetch', (url: string) => {
    const id = Number(/series\/(\d+)/.exec(String(url))?.[1])
    if (!id) return Promise.resolve(new Response('{}'))
    return new Promise<Response>((resolve) => {
      answers[id] = (status, body) => resolve(new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } }))
    })
  })
  root = createRoot(document.createElement('div'))
  await show(true)
})
afterEach(async () => {
  await act(async () => root.unmount())
  vi.unstubAllGlobals()
})

const client = new QueryClient()
function List() {
  list = useOpenNextChapter()
  return null
}
function Where() {
  at = useLocation().pathname
  return null
}
const show = (withList: boolean | 'hidden') =>
  act(async () =>
    root.render(
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/stats']}>
          <Where />
          {withList && <Activity mode={withList === 'hidden' ? 'hidden' : 'visible'}><List /></Activity>}
        </MemoryRouter>
      </QueryClientProvider>,
    ),
  )
const press = async (seriesId: number) => {
  await act(async () => void list.openNext(seriesId))
  await settle()
}

it('waits on the pressed cover, then opens the chapter', async () => {
  await press(7)
  expect([list.waiting, at]).toEqual([7, '/stats'])
  await answer(7, 200, { chapterId: 70 })
  expect([list.waiting, at]).toEqual([null, '/read/70'])
})

it('opens the series when the next chapter is not known', async () => {
  await press(8)
  await answer(8, 500, { error: 'The database is locked' })
  expect(at).toBe('/series/8')
})

it('goes nowhere for somebody who has left the list', async () => {
  await press(9)
  await show(false)
  await answer(9, 200, { chapterId: 90 })
  expect(at).toBe('/stats')
})

it('lets go of the press when a kept page is hidden and comes back before the answer', async () => {
  await press(12)
  await show('hidden')
  await show(true)
  expect(list.waiting).toBeNull()
  await answer(12, 200, { chapterId: 120 })
  expect([list.waiting, at]).toEqual([null, '/stats'])
})

it('follows the last of two presses, whichever answers first', async () => {
  await press(10)
  await press(11)
  await answer(10, 200, { chapterId: 100 })
  expect([list.waiting, at]).toEqual([11, '/stats'])
  await answer(11, 200, { chapterId: 110 })
  expect(at).toBe('/read/110')
})
