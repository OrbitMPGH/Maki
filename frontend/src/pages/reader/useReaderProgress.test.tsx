import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../api/reader', () => ({
  saveProgress: vi.fn(),
  flushProgress: vi.fn(),
}))

import { ApiError } from '../../api/client'
import { flushProgress, saveProgress } from '../../api/reader'
import { notifications } from '../../lib/toast'
import { setProgressDebounceForTest, useReaderProgress } from './useReaderProgress'

const clock = { take: () => 0, pending: () => 0 }

function Probe({ page, onFlushed }: { page: number; onFlushed?: () => void }) {
  useReaderProgress(1, 7, page, 20, undefined, true, clock, onFlushed)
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
    expect(flushProgress).toHaveBeenCalledWith(1, 7, 3, undefined, 0, 20, undefined, undefined)
  })
})

describe('useReaderProgress, a write still in flight when the reader leaves', () => {
  it('tells the pages to ask again once it is written, with nothing left to flush', async () => {
    setProgressDebounceForTest(0, 0)
    let written: () => void = () => {}
    vi.mocked(saveProgress).mockReturnValueOnce(new Promise((resolve) => (written = resolve)))
    const onFlushed = vi.fn()
    const root = createRoot(document.createElement('div'))
    await act(async () => root.render(<Probe page={0} onFlushed={onFlushed} />))
    await act(async () => root.render(<Probe page={3} onFlushed={onFlushed} />))
    await act(() => new Promise((resolve) => setTimeout(resolve, 20)))
    await act(async () => root.unmount())
    expect(onFlushed).not.toHaveBeenCalled()
    await act(async () => written())
    expect(onFlushed).toHaveBeenCalledTimes(1)
    expect(flushProgress).not.toHaveBeenCalled()
  })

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
    expect(flushProgress).toHaveBeenCalledWith(1, 7, 3, undefined, 0, 20, undefined, undefined)
  })
})

/** The hook the way ReaderPage drives it: off, and without a chapter, until the new chapter has resumed. */
function Reader({ chapterId, resumed, page }: { chapterId: number | undefined; resumed: boolean; page: number }) {
  useReaderProgress(chapterId, 7, page, 20, undefined, resumed, clock)
  return null
}

describe('useReaderProgress, over a chapter change', () => {
  const wait = () => act(() => new Promise((resolve) => setTimeout(resolve, 20)))
  const chapters = (write: typeof saveProgress | typeof flushProgress) => vi.mocked(write).mock.calls.map(([id, , page]) => [id, page])

  it('never writes the page of the chapter that was left to the one being opened', async () => {
    setProgressDebounceForTest(0, 0)
    vi.mocked(saveProgress).mockResolvedValue(undefined as never)
    vi.mocked(flushProgress).mockResolvedValue(undefined)
    const banked = vi.spyOn(clock, 'pending').mockReturnValue(5)
    const root = createRoot(document.createElement('div'))
    const show = (chapterId: number | undefined, resumed: boolean, page: number) =>
      act(async () => root.render(<Reader chapterId={chapterId} resumed={resumed} page={page} />))
    await show(1, true, 17)
    // The next chapter: first without a manifest, then with one that has not resumed. `page` is still 17.
    await show(undefined, false, 17)
    await show(2, false, 17)
    window.dispatchEvent(new PageTransitionEvent('pagehide'))
    await wait()
    expect(chapters(saveProgress)).toEqual([])
    expect(chapters(flushProgress)).toEqual([])

    await show(2, true, 0)
    await wait()
    await show(2, true, 1)
    await wait()
    await act(async () => root.unmount())
    await wait()
    const written = [...chapters(saveProgress), ...chapters(flushProgress)].filter(([id]) => id === 2)
    expect(written.length).toBeGreaterThan(0)
    expect(written.every(([, page]) => page === 0 || page === 1)).toBe(true)
    banked.mockRestore()
  })
})

describe('useReaderProgress, a position refused because the chapters were marked again', () => {
  it('says so when only the closing flush finds out', async () => {
    setProgressDebounceForTest(10_000, 10_000)
    const shown = vi.spyOn(notifications, 'show').mockImplementation(() => '')
    vi.mocked(flushProgress).mockRejectedValueOnce(new ApiError(409, 'The marks changed.', 'error.reader.startsMoved'))
    const root = createRoot(document.createElement('div'))
    await act(async () => root.render(<Probe page={0} />))
    await act(async () => root.render(<Probe page={3} />))
    await act(async () => root.unmount())
    await vi.waitFor(() => expect(shown).toHaveBeenCalledWith(expect.objectContaining({ id: 'reader-starts-moved', message: 'The marks changed.' })))
    shown.mockRestore()
  })
})
