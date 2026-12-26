import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter, useNavigate } from 'react-router-dom'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { useKeptWithScroll } from './navHistory'
import { SCROLL_PREFIX } from './pageState'

vi.mock('../nav', () => ({ pageTitle: () => null }))

let root: Root
let kept: number | null
let keep: (value: number) => void
let go: (to: string) => void

function Table() {
  ;[kept, keep] = useKeptWithScroll('chapters')
  go = useNavigate()
  return null
}

const open = async () => {
  root = createRoot(document.createElement('div'))
  await act(async () => root.render(<MemoryRouter initialEntries={['/series/7']}><Table /></MemoryRouter>))
}
beforeEach(() => sessionStorage.clear())
afterEach(() => act(async () => root.unmount()))

it('brings a number back together with the scroll offset, and not without one', async () => {
  await open()
  expect(kept).toBeNull()
  keep(3)
  await act(async () => root.unmount())

  // Left at the very top: there is no place to go back to.
  await open()
  expect(kept).toBeNull()
  await act(async () => root.unmount())

  sessionStorage.setItem(`${SCROLL_PREFIX}default:/series/7`, '900')
  await open()
  expect(kept).toBe(3)
})

it('keeps it under the entry the address moved on to', async () => {
  await open()
  await act(async () => go('/series/7?tab=chapters'))
  keep(4)
  const slots = Object.keys(sessionStorage).filter((key) => key.endsWith(':chapters'))
  expect(slots).toHaveLength(1)
  expect(slots[0]).not.toContain(':default:')
})
