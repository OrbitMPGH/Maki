import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { expect, it } from 'vitest'
import { STATS_READER, showOwnStats, usePageState } from './pageState'

it("a link to one's own reading forgets the reader Stats was last opened on", async () => {
  let reader: number | null = null
  let pick!: (id: number | null) => void
  function Stats() {
    [reader, pick] = usePageState<number | null>(STATS_READER, null)
    return null
  }
  const visit = async (change?: number) => {
    const root = createRoot(document.createElement('div'))
    await act(async () => root.render(<Stats />))
    const opened = reader
    if (change !== undefined) await act(async () => pick(change))
    await act(async () => root.unmount())
    return opened
  }

  await visit(2)
  expect(await visit()).toBe(2)
  showOwnStats()
  expect(await visit()).toBeNull()
})
