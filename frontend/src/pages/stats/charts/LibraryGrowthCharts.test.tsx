import { act, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { MantineProvider } from '@mantine/core'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { formatBytes } from '../../../format'
import {
  LibraryGrowthCharts,
  bytesAxisTicks,
  monotonePath,
  type GrowthDatum,
} from './LibraryGrowthCharts'

describe('bytesAxisTicks', () => {
  it('returns [0] for zero or negative byte maxima', () => {
    expect(bytesAxisTicks(0)).toEqual([0])
    expect(bytesAxisTicks(-100)).toEqual([0])
  })

  it('chooses round binary-unit steps for gigabyte totals', () => {
    const gb = 1024 ** 3
    const ticks = bytesAxisTicks(12.5 * gb)
    expect(ticks[0]).toBe(0)
    expect(ticks[ticks.length - 1]).toBeGreaterThanOrEqual(12.5 * gb)
    for (const tick of ticks) {
      expect(tick % gb).toBe(0)
    }
  })

  it('uses distinct whole-number ticks below 1 KiB', () => {
    const ticks = bytesAxisTicks(1)
    expect(ticks).toEqual([0, 1, 2, 3, 4])
    expect(new Set(ticks).size).toBe(ticks.length)
  })

  it('steps down one unit cleanly for 1 TB totals without odd decimal GB labels', () => {
    const tb = 1024 ** 4
    const ticks = bytesAxisTicks(tb)
    expect(ticks.map((t) => formatBytes(t))).toEqual(['0 B', '256 GB', '512 GB', '768 GB', '1 TB'])
  })
})

describe('monotonePath', () => {
  it('handles empty, single, and two-point inputs', () => {
    expect(monotonePath([])).toBe('')
    expect(monotonePath([{ x: 10, y: 20 }])).toBe('M 10 20')
    expect(
      monotonePath([
        { x: 10, y: 20 },
        { x: 50, y: 5 },
      ]),
    ).toBe('M 10 20 L 50 5')
  })

  it('emits finite cubic bezier segments without NaN for multi-point curves', () => {
    const path = monotonePath([
      { x: 0, y: 100 },
      { x: 20, y: 80 },
      { x: 40, y: 80 },
      { x: 60, y: 30 },
      { x: 80, y: 10 },
    ])
    expect(path.startsWith('M 0 100')).toBe(true)
    expect(path).toContain(' C ')
    expect(path).not.toContain('NaN')
  })
})

describe('LibraryGrowthCharts', () => {
  let root: Root
  let host: HTMLElement

  const renderNode = (node: ReactNode) =>
    act(async () => {
      root.render(<MantineProvider>{node}</MantineProvider>)
    })

  beforeEach(() => {
    ;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
    i18n.loadAndActivate({ locale: 'en', messages: {} })
    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
  })

  afterEach(async () => {
    await act(async () => root.unmount())
    host.remove()
  })

  it('renders nothing for an empty dataset', async () => {
    await renderNode(
      <LibraryGrowthCharts data={[]} metric="series" totalLabel="Total" addedLabel="Added" />,
    )
    expect(host.querySelector('svg')).toBeNull()
  })

  it('renders single-point series cleanly with a dot, bar, and TipLayer data-tip', async () => {
    const single: GrowthDatum[] = [{ bucket: 'May', total: 12, added: 3 }]
    await renderNode(
      <LibraryGrowthCharts data={single} metric="series" totalLabel="Total" addedLabel="Added" />,
    )
    const svgs = host.querySelectorAll('svg')
    expect(svgs).toHaveLength(2)
    expect(svgs[0].querySelector('circle')).not.toBeNull()
    const totalCol = svgs[0].querySelector('[data-growth-col]')
    const addedCol = svgs[1].querySelector('[data-growth-col]')
    expect(totalCol?.getAttribute('data-tip')).toBe('May · Total: 12')
    expect(addedCol?.getAttribute('data-tip')).toBe('May · Added: 3')
  })

  it('formats disk size tooltips and axis labels in bytes and supports arrow-key navigation', async () => {
    const gb = 1024 ** 3
    const data: GrowthDatum[] = [
      { bucket: 'Jan', total: 2 * gb, added: 2 * gb },
      { bucket: 'Feb', total: 5 * gb, added: 3 * gb },
      { bucket: 'Mar', total: 6 * gb, added: 1 * gb },
    ]
    await renderNode(
      <LibraryGrowthCharts data={data} metric="size" totalLabel="Total" addedLabel="Added" />,
    )
    const svgs = host.querySelectorAll('svg')
    const totalCols = svgs[0].querySelectorAll<SVGGElement>('[data-growth-col]')
    expect(totalCols).toHaveLength(3)
    expect(totalCols[1].getAttribute('data-tip')).toBe('Feb · Total: 5 GB')
    expect(svgs[0].textContent).toContain('GB')

    // Last column is the initial tab stop; ArrowLeft moves focus to the previous bucket.
    expect(totalCols[2].getAttribute('tabindex')).toBe('0')
    await act(async () => {
      totalCols[2].focus()
      totalCols[2].dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowLeft', bubbles: true }))
    })
    expect(document.activeElement).toBe(totalCols[1])
  })

  it('attaches ResizeObserver when transitioning from empty data to populated data', async () => {
    host.style.width = '720px'
    await renderNode(
      <LibraryGrowthCharts data={[]} metric="series" totalLabel="Total" addedLabel="Added" />,
    )
    expect(host.querySelector('svg')).toBeNull()

    const data: GrowthDatum[] = [
      { bucket: 'Jan', total: 10, added: 4 },
      { bucket: 'Feb', total: 14, added: 4 },
    ]
    await renderNode(
      <LibraryGrowthCharts data={data} metric="series" totalLabel="Total" addedLabel="Added" />,
    )
    await act(async () => {
      await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)))
    })
    const svg = host.querySelector('svg')!
    expect(svg.getAttribute('viewBox')).toBe('0 0 720 170')
  })

  it('uses role="group" on chart SVGs, role="img" on focusable columns, and a 2px floor on tiny non-zero bars', async () => {
    const data: GrowthDatum[] = [
      { bucket: 'Jan', total: 1000, added: 1000 },
      { bucket: 'Feb', total: 1001, added: 1 },
      { bucket: 'Mar', total: 1001, added: 0 },
    ]
    await renderNode(
      <LibraryGrowthCharts data={data} metric="series" totalLabel="Total" addedLabel="Added" />,
    )
    const svgs = host.querySelectorAll('svg')
    expect(svgs).toHaveLength(2)
    for (const svg of svgs) {
      expect(svg.getAttribute('role')).toBe('group')
      const cols = svg.querySelectorAll<SVGGElement>('[data-growth-col]')
      expect(cols).toHaveLength(3)
      for (const col of cols) {
        expect(col.getAttribute('role')).toBe('img')
        expect(col.style.outline).toBe('')
      }
    }

    // Feb has added=1 vs max=1000: proportional height would be < 0.1px, so it clamps to 2px.
    const addedCols = svgs[1].querySelectorAll<SVGGElement>('[data-growth-col]')
    const febBars = addedCols[1].querySelectorAll('rect')
    expect(febBars).toHaveLength(2)
    expect(Number(febBars[1].getAttribute('height'))).toBeGreaterThanOrEqual(2)
    // Mar has added=0: only the hit rect renders, no bar rect.
    expect(addedCols[2].querySelectorAll('rect')).toHaveLength(1)
  })
})
