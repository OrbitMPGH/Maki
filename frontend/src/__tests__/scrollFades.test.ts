import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

describe('scrollFades (#26)', () => {
  let observed: Element[] = []
  let unobserved: Element[] = []
  let triggerResize: ((entries: ResizeObserverEntry[]) => void) | null = null
  beforeEach(() => {
    vi.resetModules()
    observed = []
    unobserved = []
    triggerResize = null
    class MockResizeObserver {
      constructor(cb: (entries: ResizeObserverEntry[]) => void) { triggerResize = cb }
      observe(el: Element) { observed.push(el) }
      unobserve(el: Element) { unobserved.push(el) }
      disconnect() {}
    }
    vi.stubGlobal('ResizeObserver', MockResizeObserver)
  })
  afterEach(() => { document.body.innerHTML = ''; vi.unstubAllGlobals() })
  it('routes child resize to strip, observes later-mounted child, and unobserves removed strips', async () => {
    const { adopt } = await import('../lib/scrollFades')
    const strip = document.createElement('div')
    strip.className = 'series-tabs'
    strip.style.width = '100px'
    strip.style.overflow = 'auto'
    document.body.appendChild(strip)
    adopt()
    expect(observed).toContain(strip)
    const child = document.createElement('div')
    child.style.width = '300px'
    child.style.height = '20px'
    strip.appendChild(child)
    adopt()
    expect(observed).toContain(child)
    triggerResize?.([{ target: child } as unknown as ResizeObserverEntry])
    await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)))
    expect(strip.hasAttribute('data-fade-end')).toBe(true)
    expect(child.hasAttribute('data-fade-end')).toBe(false)
    strip.remove()
    adopt()
    expect(unobserved).toContain(strip)
    expect(unobserved).toContain(child)
  })
})
