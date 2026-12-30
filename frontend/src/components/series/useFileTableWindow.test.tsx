import { act, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { FILE_WINDOW_THRESHOLD, useFileTableWindow, type WindowableFileRow } from './useFileTableWindow'

function makeFiles(count: number): WindowableFileRow[] {
  return Array.from({ length: count }, (_, i) => ({
    relativePath: `Series/Ch ${String(i + 1).padStart(4, '0')}.cbz`,
  }))
}

function Harness({ files }: { files: WindowableFileRow[] }) {
  const [tbody, setTbody] = useState<HTMLTableSectionElement | null>(null)
  const win = useFileTableWindow(files, tbody, 'test')
  const slice = files.slice(win.start, win.end)

  return (
    <table data-window-active={String(win.active)} data-pad-top={win.padTop} data-pad-bottom={win.padBottom}>
      <tbody ref={setTbody}>
        {win.padTop > 0 && (
          <tr className="chapter-virtual-spacer" data-spacer="top" style={{ height: win.padTop }}>
            <td />
          </tr>
        )}
        {slice.map((row, offset) => (
          <tr
            key={row.relativePath}
            data-file-idx={win.start + offset}
            style={{ height: 49, display: 'block' }}
          >
            <td>
              <button type="button">{row.relativePath}</button>
            </td>
          </tr>
        ))}
        {win.padBottom > 0 && (
          <tr className="chapter-virtual-spacer" data-spacer="bottom" style={{ height: win.padBottom }}>
            <td />
          </tr>
        )}
      </tbody>
    </table>
  )
}

describe('useFileTableWindow', () => {
  let host: HTMLElement
  let root: Root

  beforeEach(() => {
    ;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
  })

  afterEach(async () => {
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
    window.scrollTo(0, 0)
  })
})
