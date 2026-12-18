import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../api/reader', () => ({
  saveProgress: vi.fn(),
  flushProgress: vi.fn(),
}))

import { flushProgress, saveProgress } from '../../api/reader'
import { setProgressDebounceForTest, useReaderProgress } from './useReaderProgress'

const clock = { take: () => 0, pending: () => 0 }

function Probe({ page }: { page: number }) {
  useReaderProgress(1, 7, page, 20, undefined, true, clock)
  return null
}

afterEach(() => {
  setProgressDebounceForTest(null)
  vi.mocked(saveProgress).mockReset()
  vi.mocked(flushProgress).mockReset()
})

// L23-03: a failed position write was never sent again, so a blip at the wrong moment lost the place.
describe('useReaderProgress', () => {
  it('sends a position again on the closing flush when its write failed', async () => {
    setProgressDebounceForTest(0, 0)
    vi.mocked(saveProgress).mockRejectedValueOnce(new TypeError('Failed to fetch'))
    vi.mocked(flushProgress).mockResolvedValue(undefined)
    const host = document.createElement('div')
    const root = createRoot(host)
    await act(async () => root.render(<Probe page={0} />))
    await act(async () => root.render(<Probe page={3} />))
    await act(() => new Promise((resolve) => setTimeout(resolve, 20)))
    expect(saveProgress).toHaveBeenCalledTimes(1)

    await act(async () => root.unmount())
    await act(() => new Promise((resolve) => setTimeout(resolve, 20)))
    expect(flushProgress).toHaveBeenCalledWith(1, 7, 3, undefined, 0, 20, undefined)
  })
})

describe('useReaderProgress, a write still in flight when the reader leaves', () => {
  it('is sent again by the closing flush once it fails', async () => {
    setProgressDebounceForTest(0, 0)
    let fail: (error: unknown) => void = () => {}
    vi.mocked(saveProgress).mockReturnValueOnce(new Promise((_, reject) => (fail = reject)))
    vi.mocked(flushProgress).mockResolvedValue(undefined)
    const host = document.createElement('div')
    const root = createRoot(host)
    await act(async () => root.render(<Probe page={0} />))
    await act(async () => root.render(<Probe page={3} />))
    await act(() => new Promise((resolve) => setTimeout(resolve, 20)))
    expect(saveProgress).toHaveBeenCalledTimes(1)

    await act(async () => root.unmount())
    expect(flushProgress).not.toHaveBeenCalled()
    await act(async () => fail(new TypeError('Failed to fetch')))
    await act(() => new Promise((resolve) => setTimeout(resolve, 20)))
    expect(flushProgress).toHaveBeenCalledWith(1, 7, 3, undefined, 0, 20, undefined)
  })
})
