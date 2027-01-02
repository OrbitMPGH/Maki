import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { WindowedItems } from './LibraryGroupHeader'

const items = Array.from({ length: 100 }, (_, i) => i)
const host = document.createElement('div')
const root = createRoot(host)
let slices: number[] = []

const show = (inView?: number, upTo?: number) =>
  act(async () => {
    root.render(
      <WindowedItems items={items} enabled={false} inView={inView} upTo={upTo}>
        {(slice) => {
          slices.push(slice.length)
          return slice.length
        }}
      </WindowedItems>,
    )
  })

describe('WindowedItems', () => {
  afterEach(() => {
    act(() => root.render(null))
    slices = []
  })

  it('mounts what fills the window at first, and never less than its usual first batch', async () => {
    await show(40)
    expect(slices[0]).toBe(40)
    act(() => root.render(null))
    slices = []
    await show()
    expect(slices[0]).toBe(28)
  })

  it('mounts the rows up to the place to keep, and a first batch after it, at once', async () => {
    await show(undefined, 50)
    expect(slices[0]).toBe(78)
  })

  it('says that rows are still coming until all are there', async () => {
    const list = document.createElement('div')
    const listRoot = createRoot(list)
    const filling: boolean[] = []
    act(() =>
      listRoot.render(
        <WindowedItems items={items} enabled={false}>
          {(slice, innerRef) => (
            <div ref={innerRef} data-rows={slice.length} />
          )}
        </WindowedItems>,
      ),
    )
    filling.push(list.querySelector('[data-filling]') !== null)
    await vi.waitFor(() => expect(list.querySelector('[data-rows="100"]')).toBeTruthy())
    filling.push(list.querySelector('[data-filling]') !== null)
    expect(filling).toEqual([true, false])
    act(() => listRoot.unmount())
  })
})
