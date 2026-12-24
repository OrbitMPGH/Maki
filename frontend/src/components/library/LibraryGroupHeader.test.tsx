import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, describe, expect, it } from 'vitest'
import { WindowedItems } from './LibraryGroupHeader'

const items = Array.from({ length: 100 }, (_, i) => i)
const host = document.createElement('div')
const root = createRoot(host)
let slices: number[] = []

const show = (inView?: number) =>
  act(async () => {
    root.render(
      <WindowedItems items={items} enabled={false} inView={inView}>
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
})
