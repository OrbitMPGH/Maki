import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, beforeEach, expect, it } from 'vitest'
import { usePairStarts } from './pairShift'
import type { PairRun } from './useSpreads'

const FIRST: PairRun = { start: 0, end: 6, offset: true, shifted: false }
const SECOND: PairRun = { start: 7, end: 12, offset: false, shifted: false }

let hook: ReturnType<typeof usePairStarts>
function Reader({ remember, pageCount }: { remember: boolean; pageCount: number }) {
  hook = usePairStarts(5, pageCount, remember)
  return null
}

let root: ReturnType<typeof createRoot>
const show = (remember = true, pageCount = 12) =>
  act(async () => root.render(<Reader remember={remember} pageCount={pageCount} />))
const shift = (run: PairRun, start: number | null) => act(async () => hook.setStart(run, start))
/** Closes the reader and opens it again, so only what was stored is left. */
const reopen = async (pageCount = 12) => {
  await act(async () => root.unmount())
  root = createRoot(document.createElement('div'))
  await show(true, pageCount)
}

beforeEach(() => {
  localStorage.clear()
  root = createRoot(document.createElement('div'))
})
afterEach(() => act(async () => root.unmount()))

it('remembers one start per run and forgets it when it is taken back', async () => {
  await show()
  await shift(FIRST, 2)
  await shift(FIRST, 4)
  await shift(SECOND, 8)
  await reopen()
  expect(hook.starts).toEqual([4, 8])
  await shift(FIRST, null)
  await reopen()
  expect(hook.starts).toEqual([8])
  await reopen(13)
  expect(hook.starts).toEqual([])
})

it('never stores an Incognito shift, not even with a later one', async () => {
  await show(false)
  await shift(FIRST, 2)
  await show(true)
  await shift(SECOND, 8)
  expect(hook.starts).toEqual([2, 8])
  await reopen()
  expect(hook.starts).toEqual([8])
})
