import { act, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MantineProvider } from '@mantine/core'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

let pendingRestore: number | null = null
const scrollListeners = new Set<() => void>()

vi.mock('../lib/navHistory', async (importOriginal) => ({
  ...(await importOriginal<object>()),
  pendingScrollRestore: () => pendingRestore,
  onScrollRestored: (fn: () => void) => {
    scrollListeners.add(fn)
    return () => scrollListeners.delete(fn)
  },
}))

import { DeferredStatsSection } from './StatsPage'

let root: Root
let host: HTMLElement

const renderNode = (node: ReactNode) =>
  act(async () => {
    root.render(<MantineProvider>{node}</MantineProvider>)
  })

describe('DeferredStatsSection', () => {
  const originalRaf = window.requestAnimationFrame
  const originalCancelRaf = window.cancelAnimationFrame
  const originalRic = window.requestIdleCallback
  const originalCancelRic = window.cancelIdleCallback
  const originalIo = globalThis.IntersectionObserver

  let rafCallbacks: Array<{ id: number; cb: FrameRequestCallback }> = []
  let ricCallbacks: Array<{ id: number; cb: IdleRequestCallback }> = []
  let nextId = 1

  beforeEach(() => {
    ;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
    pendingRestore = null
    scrollListeners.clear()
    rafCallbacks = []
    ricCallbacks = []
    nextId = 1

    window.requestAnimationFrame = vi.fn((cb: FrameRequestCallback) => {
      const id = nextId++
      rafCallbacks.push({ id, cb })
      return id
    })
    window.cancelAnimationFrame = vi.fn((id: number) => {
      rafCallbacks = rafCallbacks.filter((entry) => entry.id !== id)
    })
    window.requestIdleCallback = vi.fn((cb: IdleRequestCallback) => {
      const id = nextId++
      ricCallbacks.push({ id, cb })
      return id
    })
    window.cancelIdleCallback = vi.fn((id: number) => {
      ricCallbacks = ricCallbacks.filter((entry) => entry.id !== id)
    })
    // Disable IntersectionObserver so the frame/idle path is exercised directly.
    globalThis.IntersectionObserver = undefined as unknown as typeof IntersectionObserver

    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
  })

  afterEach(async () => {
    await act(async () => root.unmount())
    host.remove()
    window.requestAnimationFrame = originalRaf
    window.cancelAnimationFrame = originalCancelRaf
    window.requestIdleCallback = originalRic
    window.cancelIdleCallback = originalCancelRic
    globalThis.IntersectionObserver = originalIo
    vi.restoreAllMocks()
  })

  it('mounts index 0 immediately on first render', async () => {
    await renderNode(
      <DeferredStatsSection index={0}>
        <div data-testid="sec-0">Reading</div>
      </DeferredStatsSection>,
    )
    expect(host.querySelector('[data-testid="sec-0"]')?.textContent).toBe('Reading')
    expect(window.requestAnimationFrame).not.toHaveBeenCalled()
  })

  it('mounts below-the-fold sections immediately after first frame and idle callback', async () => {
    await renderNode(
      <DeferredStatsSection index={3}>
        <div data-testid="sec-3">Library</div>
      </DeferredStatsSection>,
    )
    expect(host.querySelector('[data-testid="sec-3"]')).toBeNull()
    expect(rafCallbacks).toHaveLength(1)
    expect(ricCallbacks).toHaveLength(0)

    await act(async () => {
      const first = rafCallbacks.shift()!
      first.cb(16)
    })
    expect(host.querySelector('[data-testid="sec-3"]')).toBeNull()
    expect(ricCallbacks).toHaveLength(1)

    await act(async () => {
      const idle = ricCallbacks.shift()!
      idle.cb({ didTimeout: false, timeRemaining: () => 16 })
    })
    expect(host.querySelector('[data-testid="sec-3"]')?.textContent).toBe('Library')
  })

  it('falls back to a second animation frame when requestIdleCallback is unavailable', async () => {
    window.requestIdleCallback = undefined as unknown as typeof window.requestIdleCallback

    await renderNode(
      <DeferredStatsSection index={2}>
        <div data-testid="sec-2">Taste</div>
      </DeferredStatsSection>,
    )
    expect(host.querySelector('[data-testid="sec-2"]')).toBeNull()
    expect(rafCallbacks).toHaveLength(1)

    await act(async () => {
      rafCallbacks.shift()!.cb(16)
    })
    expect(host.querySelector('[data-testid="sec-2"]')).toBeNull()
    expect(rafCallbacks).toHaveLength(1)

    await act(async () => {
      rafCallbacks.shift()!.cb(32)
    })
    expect(host.querySelector('[data-testid="sec-2"]')?.textContent).toBe('Taste')
  })

  it('mounts immediately when restoring scroll on back navigation', async () => {
    pendingRestore = 640
    await renderNode(
      <DeferredStatsSection index={4}>
        <div data-testid="sec-4">Progress</div>
      </DeferredStatsSection>,
    )
    expect(host.querySelector('[data-testid="sec-4"]')?.textContent).toBe('Progress')
    expect(window.requestAnimationFrame).not.toHaveBeenCalled()
  })

  it('cancels scheduled frame and idle callbacks on unmount', async () => {
    await renderNode(
      <DeferredStatsSection index={1}>
        <div data-testid="sec-1">Rhythm</div>
      </DeferredStatsSection>,
    )
    await act(async () => {
      rafCallbacks.shift()!.cb(16)
    })
    expect(ricCallbacks).toHaveLength(1)

    await act(async () => root.unmount())
    expect(window.cancelIdleCallback).toHaveBeenCalledTimes(1)
    expect(ricCallbacks).toHaveLength(0)
    // Recreate root for afterEach cleanup.
    root = createRoot(host)
  })
})
