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
})
