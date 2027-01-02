import { act, createElement } from 'react'
import { createRoot } from 'react-dom/client'
import { describe, expect, it } from 'vitest'
import { shorterColumn, useGlanceColumn } from './useGlanceColumn'

const glance = { main: 420, aside: 640 }

describe('shorterColumn', () => {
  it('goes under the tags when the reviews already run longer', () => {
    expect(shorterColumn(470, 780, glance, 20)).toBe('main')
  })

  it('stays under the reviews when the tags run longer', () => {
    expect(shorterColumn(1400, 500, glance, 20)).toBe('aside')
  })

  it('weighs the panel at the width it would have', () => {
    expect(shorterColumn(600, 500, glance, 20)).toBe('main')
    expect(shorterColumn(600, 500, { main: 640, aside: 640 }, 20)).toBe('aside')
  })

  it('stays beside when it would not make the window shorter', () => {
    expect(shorterColumn(600, 600, { main: 400, aside: 400 }, 20)).toBe('aside')
  })

  it('never leaves the side column empty', () => {
    expect(shorterColumn(100, 0, glance, 20)).toBe('aside')
  })
})

it('places the panel once the content of a window opened again is there', async () => {
  const box = (ref: unknown, width: number, ...children: unknown[]) =>
    createElement('div', { ref, style: { width, display: 'flex', flexDirection: 'column' } } as object, ...(children as string[]))
  const panel = (height: number) => createElement('div', { key: height, style: { height, flex: 'none' } })
  let column = ''
  function Window({ shown, tags }: { shown: boolean; tags: number }) {
    const at = useGlanceColumn({ detailId: '1', reviewCount: 0, oneColumn: false })
    column = at.column
    if (!shown) return null
    const glance = createElement('div', { key: 'glance', ref: at.glanceRef, style: { height: 300, flex: 'none' } })
    return createElement(
      'div',
      { ref: at.splitRef, style: { width: 1000 } },
      box(at.mainRef, 600, panel(tags), column === 'main' && glance),
      box(at.asideRef, 400, panel(780), column === 'aside' && glance),
    )
  }
  const host = document.body.appendChild(document.createElement('div'))
  const root = createRoot(host)
  const show = (shown: boolean) => act(async () => root.render(createElement(Window, { shown, tags: 470 })))
  // The window's transition draws its content a frame after the details are known.
  await show(false)
  await show(true)
  expect(column).toBe('main')
  await act(async () => root.unmount())
  host.remove()
})
