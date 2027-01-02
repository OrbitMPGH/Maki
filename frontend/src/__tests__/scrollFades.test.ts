import '../theme.css'
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

describe('scrollFades (#26)', () => {
  let observed: Element[] = []
  let unobserved: Element[] = []
  // The module is evaluated once for the whole file, so this is set once too.
  let triggerResize: ((entries: ResizeObserverEntry[]) => void) | null = null

  beforeEach(() => {
    vi.resetModules()
    observed = []
    unobserved = []

    class MockResizeObserver {
      constructor(cb: (entries: ResizeObserverEntry[]) => void) {
        triggerResize = cb
      }
      observe(el: Element) {
        observed.push(el)
      }
      unobserve(el: Element) {
        unobserved.push(el)
      }
      disconnect() {}
    }

    vi.stubGlobal('ResizeObserver', MockResizeObserver)
  })

  afterEach(() => {
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('routes child resize to strip, observes later-mounted child, and unobserves removed strips', async () => {
    const { adopt } = await import('../lib/scrollFades')

    const strip = document.createElement('div')
    strip.className = 'series-tabs'
    strip.style.width = '100px'
    strip.style.overflow = 'auto'
    document.body.appendChild(strip)

    // First adopt: no child yet.
    adopt()
    expect(observed).toContain(strip)

    // Mount child later and re-adopt: child should now be observed.
    const child = document.createElement('div')
    child.style.width = '300px'
    child.style.flex = 'none'
    child.style.height = '20px'
    strip.appendChild(child)
    adopt()
    expect(observed).toContain(child)

    // ResizeObserver fires for child: fade attributes must land on strip, not child.
    triggerResize?.([{ target: child } as unknown as ResizeObserverEntry])
    await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)))
    expect(strip.hasAttribute('data-fade-end')).toBe(true)
    expect(child.hasAttribute('data-fade-end')).toBe(false)

    // Remove strip and adopt: both strip and child must be unobserved.
    strip.remove()
    adopt()
    expect(unobserved).toContain(strip)
    expect(unobserved).toContain(child)
  })

  it('marks a strip again when a later item grows, and shows no start fade for an active first item', async () => {
    const strip = document.createElement('div')
    strip.className = 'series-tabs'
    Object.assign(strip.style, { width: '300px', overflow: 'auto', gap: '0', padding: '0' })
    const tabs = [0, 1, 2].map((i) => {
      const tab = document.createElement('button')
      Object.assign(tab.style, { flex: 'none', width: '90px', height: '20px', padding: '0' })
      if (i === 0) tab.setAttribute('aria-selected', 'true')
      strip.append(tab)
      return tab
    })
    document.body.append(strip)
    const { adopt } = await import('../lib/scrollFades')
    adopt()
    expect(strip.hasAttribute('data-fade-end')).toBe(false)
    expect(observed).toContain(tabs[1])

    tabs[1].style.width = '200px'
    triggerResize?.([{ target: tabs[1] } as unknown as ResizeObserverEntry])
    await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)))
    expect(strip.hasAttribute('data-fade-end')).toBe(true)

    // The same row on first sight: its first tab is as far to the start as it goes.
    const again = strip.cloneNode(true) as HTMLElement
    again.querySelectorAll('.strip-arrow').forEach((arrow) => arrow.remove())
    again.removeAttribute('data-fade-end')
    strip.replaceWith(again)
    adopt()
    expect(again.hasAttribute('data-fade-end')).toBe(true)
    expect(again.hasAttribute('data-fade-start')).toBe(false)
  })

  describe('the arrows', () => {
    const settled = () => new Promise((r) => setTimeout(r, 100))

    /** Eight chips of 100px with a 10px gap in a strip 300px wide. Each press on one is counted. */
    async function strip(dir: 'ltr' | 'rtl') {
      const pressed = vi.fn()
      const el = document.createElement('div')
      el.className = 'chip-strip'
      el.dir = dir
      el.style.setProperty('--mantine-spacing-lg', '20px')
      Object.assign(el.style, { width: '300px', gap: '10px', margin: '0', boxSizing: 'border-box' })
      for (let i = 0; i < 8; i++) {
        const chip = document.createElement('button')
        chip.textContent = `Chip ${i}`
        Object.assign(chip.style, { flex: 'none', width: '100px', height: '30px' })
        chip.addEventListener('click', pressed)
        el.append(chip)
      }
      el.addEventListener('click', pressed)
      document.body.append(el)
      const width = el.scrollWidth
      const { adopt } = await import('../lib/scrollFades')
      adopt()
      return { el, pressed, width }
    }
    /** What a finger on the middle of this edge meets. */
    const under = (el: HTMLElement, side: 'left' | 'right') => {
      const box = el.getBoundingClientRect()
      const x = side === 'right' ? box.right - 16 : box.left + 16
      return document.elementFromPoint(x, box.top + box.height / 2) as HTMLElement
    }

    it.each([
      ['ltr', 'right', 'left'],
      ['rtl', 'left', 'right'],
    ] as const)('scroll a %s strip there and back and press nothing in it', async (dir, ahead, behind) => {
      const { el, pressed, width } = await strip(dir)
      expect(el.scrollWidth).toBe(width)
      expect(el.hasAttribute('data-fade-start')).toBe(false)

      const on = under(el, ahead)
      expect(on.dataset.edge).toBe('end')
      on.click()
      await settled()
      expect(Math.abs(el.scrollLeft)).toBeGreaterThan(100)
      expect(Math.sign(el.scrollLeft)).toBe(dir === 'rtl' ? -1 : 1)
      expect(el.hasAttribute('data-fade-start')).toBe(true)

      under(el, ahead).click()
      under(el, ahead).click()
      under(el, ahead).click()
      await settled()
      expect(el.hasAttribute('data-fade-end')).toBe(false)
      expect(under(el, ahead).className).not.toBe('strip-arrow')

      for (let i = 0; i < 4; i++) {
        const back = under(el, behind)
        if (back.dataset.edge === 'start') back.click()
        await settled()
      }
      expect(el.scrollLeft).toBe(0)
      expect(pressed).not.toHaveBeenCalled()
    })

    it('are not drawn on a strip that fits', async () => {
      const { el } = await strip('ltr')
      el.remove()
      const fits = document.createElement('div')
      fits.className = 'chip-strip'
      fits.innerHTML = '<button>One</button>'
      document.body.append(fits)
      const { adopt } = await import('../lib/scrollFades')
      adopt()
      expect(fits.querySelector('.strip-arrow')).toBeNull()
    })
  })
})
