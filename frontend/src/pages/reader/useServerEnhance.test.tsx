import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Spied on, not replaced by factories: the two modules import each other's graph, and factories that
// load their originals wait on each other for ever.
vi.mock('../../api/reader', { spy: true })
vi.mock('../../api/signalr', { spy: true })

import { cancelServerEnhance, requestServerEnhance } from '../../api/reader'
import { useHubConnected, useHubEvent } from '../../api/signalr'
import { useServerEnhance, type AutoPages } from './useServerEnhance'

const COUNT = 40

interface ProbeProps {
  chapter?: number
  page: number
  auto?: AutoPages | null
  placed?: boolean
  whole?: boolean
}

function Probe({ chapter = 1, page, auto = null, placed = true, whole = false }: ProbeProps) {
  const pages = Array.from({ length: 4 }, (_, index) => page + index).filter((index) => index < COUNT)
  useServerEnhance(chapter, 'maki-2x', pages, 'v1', auto, null, !placed ? undefined : whole ? { from: page, pageCount: COUNT } : null)
  return null
}

let root: Root

const show = (props: ProbeProps) => act(async () => root.render(<Probe {...props} />))
const pass = (ms: number) => act(async () => void (await vi.advanceTimersByTimeAsync(ms)))
const asked = () => vi.mocked(requestServerEnhance).mock.calls.map((call) => call[2])

beforeEach(() => {
  vi.useFakeTimers()
  vi.mocked(useHubConnected).mockReturnValue(true)
  vi.mocked(useHubEvent).mockImplementation(() => {})
  vi.mocked(cancelServerEnhance).mockImplementation(() => Promise.resolve())
  vi.mocked(requestServerEnhance).mockImplementation(async (_chapter, _model, pages) => ({
    pages: pages.map((page) => ({ page, state: 'queued' as const })),
  }) as Awaited<ReturnType<typeof requestServerEnhance>>)
  root = createRoot(document.createElement('div'))
})

afterEach(async () => {
  await act(async () => root.unmount())
  vi.mocked(requestServerEnhance).mockReset()
  vi.mocked(cancelServerEnhance).mockReset()
  vi.useRealTimers()
})

describe('useServerEnhance', () => {
  it('asks at once for a chapter just opened and for a jump ahead', async () => {
    await show({ page: 0 })
    await pass(1)
    expect(asked()).toEqual([[0, 1, 2, 3]])

    await pass(1000)
    await show({ page: 20 })
    await pass(1)
    expect(asked()).toEqual([[0, 1, 2, 3], [20, 21, 22, 23]])

    await pass(1000)
    await show({ chapter: 2, page: 0 })
    await pass(1)
    expect(asked()).toHaveLength(3)
  })

  it('waits for the reader to settle on a turn, a jump back and a run of jumps', async () => {
    await show({ page: 10 })
    await pass(1000)
    await show({ page: 11 })
    await pass(200)
    expect(asked()).toHaveLength(1)
    await pass(100)
    expect(asked()).toHaveLength(2)

    await pass(1000)
    await show({ page: 2 })
    await pass(200)
    expect(asked()).toHaveLength(2)
    await pass(100)
    expect(asked()).toHaveLength(3)

    await pass(1000)
    await show({ page: 20 })
    await pass(50)
    expect(asked()).toHaveLength(4)
    for (const page of [25, 30, 35]) {
      await show({ page })
      await pass(50)
    }
    expect(asked()).toHaveLength(4)
    await pass(250)
    expect(asked().slice(4)).toEqual([[35, 36, 37, 38]])
  })

  it('does not ask for the first page before the saved position is applied', async () => {
    await show({ page: 0, placed: false })
    await pass(1000)
    await show({ page: 12 })
    await pass(1)
    expect(asked()).toEqual([[12, 13, 14, 15]])
  })

  it('keeps the next chapter queued by Whole chapter while that chapter loads', async () => {
    await show({ page: 0, whole: true })
    await pass(1000)
    await show({ chapter: 2, page: 0, placed: false })
    await pass(10)
    await show({ chapter: 2, page: 0, whole: true })
    await pass(1000)
    expect(cancelServerEnhance).not.toHaveBeenCalled()

    await show({ chapter: 2, page: 0 })
    expect(cancelServerEnhance).toHaveBeenCalledTimes(1)
  })

  it('knows a jump back from a jump ahead past pages Auto shows plain', async () => {
    const auto = { wanted: new Set([2, 10]), plain: new Set([20, 21, 22, 23]) }
    await show({ page: 2, auto })
    await pass(1000)
    await show({ page: 20, auto })
    await pass(1000)
    const before = asked().length
    await show({ page: 10, auto })
    await pass(200)
    expect(asked()).toHaveLength(before)
    await pass(100)
    expect(asked()).toHaveLength(before + 1)
  })

  it('does not overtake a request still on its way', async () => {
    let answer = () => {}
    vi.mocked(requestServerEnhance).mockImplementationOnce(() => new Promise((resolve) => (answer = () => resolve({ pages: [] } as never))))
    await show({ page: 0 })
    await pass(1000)
    await show({ page: 20 })
    await pass(1)
    expect(asked()).toHaveLength(1)
    await pass(250)
    expect(asked()).toHaveLength(2)
    answer()
  })

  it('does not hurry pages Auto measured ahead of the one on screen', async () => {
    const plain = new Set<number>()
    await show({ page: 0, auto: { wanted: new Set([1]), plain } })
    await pass(50)
    expect(asked()).toHaveLength(0)
    await show({ page: 0, auto: { wanted: new Set([0, 1]), plain } })
    await pass(1)
    expect(asked()).toEqual([[0, 1]])
  })
})
