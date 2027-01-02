import { act, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { FILE_WINDOW_THRESHOLD, useFileTableWindow, type WindowableFileRow } from './useFileTableWindow'

function makeFiles(count: number): WindowableFileRow[] {
  return Array.from({ length: count }, (_, i) => ({
    relativePath: `Series/Ch ${String(i + 1).padStart(4, '0')}.cbz`,
  }))
}

function Harness({
  files,
  resetKey = 'test',
  width = 900,
  hidden = false,
  rowHeight = () => 49,
}: {
  files: WindowableFileRow[]
  resetKey?: string
  width?: number
  hidden?: boolean
  rowHeight?: (index: number) => number
}) {
  const [tbody, setTbody] = useState<HTMLTableSectionElement | null>(null)
  const win = useFileTableWindow(files, tbody, resetKey)
  const slice = files.slice(win.start, win.end)

  return (
    <div style={{ width, display: hidden ? 'none' : 'block' }}>
      <table
        style={{ width: '100%' }}
        data-window-active={String(win.active)}
        data-start={win.start}
        data-end={win.end}
        data-pad-top={win.padTop}
        data-pad-bottom={win.padBottom}
      >
        <tbody ref={setTbody} style={{ display: 'block', width: '100%' }}>
          {win.padTop > 0 && (
            <tr className="chapter-virtual-spacer" data-spacer="top" style={{ height: win.padTop, display: 'block' }}>
              <td />
            </tr>
          )}
          {slice.map((row, offset) => {
            const idx = win.start + offset
            return (
              <tr
                key={row.relativePath}
                data-file-idx={idx}
                style={{ height: rowHeight(idx), display: 'block' }}
              >
                <td>
                  <button type="button">{row.relativePath}</button>
                </td>
              </tr>
            )
          })}
          {win.padBottom > 0 && (
            <tr className="chapter-virtual-spacer" data-spacer="bottom" style={{ height: win.padBottom, display: 'block' }}>
              <td />
            </tr>
          )}
        </tbody>
      </table>
    </div>
  )
}

const settleMeasurements = async () => {
  await act(async () => {
    await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)))
  })
  await act(async () => {
    await new Promise((resolve) => window.setTimeout(resolve, 200))
  })
  await act(async () => {
    await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)))
  })
}

describe('useFileTableWindow', () => {
  let host: HTMLElement
  let root: Root

  beforeEach(() => {
    ;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
    window.scrollTo(0, 0)
    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
  })

  afterEach(async () => {
    window.scrollTo(0, 0)
    await act(async () => root.unmount())
    host.remove()
    vi.restoreAllMocks()
  })

  it('renders every file row without spacers below FILE_WINDOW_THRESHOLD', async () => {
    const files = makeFiles(FILE_WINDOW_THRESHOLD - 1)
    await act(async () => {
      root.render(<Harness files={files} />)
    })

    const table = host.querySelector('table')!
    expect(table.dataset.windowActive).toBe('false')
    expect(host.querySelectorAll('tr[data-file-idx]')).toHaveLength(FILE_WINDOW_THRESHOLD - 1)
    expect(host.querySelector('tr.chapter-virtual-spacer')).toBeNull()
  })

  it('windows file rows at or above FILE_WINDOW_THRESHOLD and mounts spacers for offscreen rows', async () => {
    const files = makeFiles(300)
    await act(async () => {
      root.render(<Harness files={files} />)
    })

    const table = host.querySelector('table')!
    expect(table.dataset.windowActive).toBe('true')
    const renderedRows = host.querySelectorAll('tr[data-file-idx]')
    expect(renderedRows.length).toBeGreaterThan(0)
    expect(renderedRows.length).toBeLessThan(120)
    expect(Number(table.dataset.padBottom)).toBeGreaterThan(0)
    expect(host.querySelector('tr[data-spacer="bottom"]')).not.toBeNull()
  })

  it('shifts the rendered slice and top spacer when scrolling deep into the file list', async () => {
    const files = makeFiles(400)
    await act(async () => {
      root.render(<Harness files={files} />)
    })

    await act(async () => {
      window.scrollTo(0, 8000)
      window.dispatchEvent(new Event('scroll'))
      await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)))
    })

    const table = host.querySelector('table')!
    const indices = [...host.querySelectorAll<HTMLElement>('tr[data-file-idx]')].map((tr) =>
      Number(tr.dataset.fileIdx),
    )
    expect(indices.length).toBeGreaterThan(0)
    expect(indices.length).toBeLessThan(120)
    expect(indices[0]).toBeGreaterThan(100)
    expect(Number(table.dataset.padTop)).toBeGreaterThan(4000)
  })

  it('handles mixed-height rows cleanly when scrolling down and back up', async () => {
    const files = makeFiles(220)
    const mixedHeight = (idx: number) => (idx % 2 === 0 ? 96 : 48)
    await act(async () => {
      root.render(<Harness files={files} rowHeight={mixedHeight} />)
    })
    await settleMeasurements()

    await act(async () => {
      window.scrollTo(0, 7000)
      window.dispatchEvent(new Event('scroll'))
      await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)))
    })
    await settleMeasurements()

    const deepStart = Number(host.querySelector('table')!.dataset.start)
    expect(deepStart).toBeGreaterThan(40)

    await act(async () => {
      window.scrollTo(0, 2000)
      window.dispatchEvent(new Event('scroll'))
      await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)))
    })
    await settleMeasurements()

    const table = host.querySelector('table')!
    const upStart = Number(table.dataset.start)
    expect(upStart).toBeLessThan(deepStart)
    expect(upStart).toBeGreaterThan(0)
    expect(Number(table.dataset.padTop)).toBeGreaterThan(0)
  })

  it('re-measures mounted rows after width resize even when the visible index range stays identical', async () => {
    const files = makeFiles(200)
    await act(async () => {
      root.render(<Harness files={files} width={900} rowHeight={() => 49} />)
    })
    await settleMeasurements()

    const table = host.querySelector('table')!
    const initialStart = Number(table.dataset.start)
    const initialEnd = Number(table.dataset.end)
    const initialPadBottom = Number(table.dataset.padBottom)

    // Narrow the container and double row height while staying at scrollTop 0.
    await act(async () => {
      root.render(<Harness files={files} width={480} rowHeight={() => 98} />)
    })
    await settleMeasurements()

    expect(Number(table.dataset.start)).toBe(initialStart)
    expect(Number(table.dataset.end)).toBeLessThanOrEqual(initialEnd)
    expect(Number(table.dataset.padBottom)).toBeGreaterThan(initialPadBottom * 1.5)
  })

  it('resets and re-measures heights when layoutResetKey changes', async () => {
    const files = makeFiles(200)
    await act(async () => {
      root.render(<Harness files={files} resetKey="view" rowHeight={() => 49} />)
    })
    await settleMeasurements()

    const table = host.querySelector('table')!
    const before = Number(table.dataset.padBottom)

    await act(async () => {
      root.render(<Harness files={files} resetKey="select" rowHeight={() => 92} />)
    })
    await settleMeasurements()

    expect(Number(table.dataset.padBottom)).toBeGreaterThan(before * 1.5)
  })

  it('preserves measured heights when the tab hides to width 0 and shows again', async () => {
    const files = makeFiles(200)
    await act(async () => {
      root.render(<Harness files={files} width={900} rowHeight={() => 90} />)
    })
    await settleMeasurements()

    const table = host.querySelector('table')!
    const measuredPadBottom = Number(table.dataset.padBottom)
    expect(measuredPadBottom).toBeGreaterThan(12000)

    await act(async () => {
      root.render(<Harness files={files} width={900} hidden rowHeight={() => 90} />)
    })
    await settleMeasurements()
    expect(Number(table.dataset.padBottom)).toBe(measuredPadBottom)

    await act(async () => {
      root.render(<Harness files={files} width={900} hidden={false} rowHeight={() => 90} />)
    })
    await settleMeasurements()
    expect(Number(table.dataset.padBottom)).toBe(measuredPadBottom)
  })

  it('keeps a keyboard-focused row mounted within the focus retention window while scrolling', async () => {
    const files = makeFiles(300)
    await act(async () => {
      root.render(<Harness files={files} />)
    })

    const button = host.querySelector<HTMLButtonElement>('tr[data-file-idx="5"] button')!
    await act(async () => {
      window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Tab' }))
      button.focus({ focusVisible: true } as FocusOptions)
    })

    // Scroll far enough that row 5 would normally leave the top overscan, but stays within 40 rows.
    await act(async () => {
      window.scrollTo(0, 1700)
      window.dispatchEvent(new Event('scroll'))
      await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)))
    })

    expect(host.querySelector('tr[data-file-idx="5"]')).not.toBeNull()
  })
})
