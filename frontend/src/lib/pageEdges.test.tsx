import { act, useRef, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, test, vi } from 'vitest'
import { pageTopEdge, useBottomEdge } from './pageEdges'

function Bar({ owner, height, bottom = 0, arriving }: { owner: string; height: number; bottom?: number; arriving?: boolean }) {
  const ref = useRef<HTMLDivElement>(null)
  useBottomEdge(owner, ref)
  return <div ref={ref} style={{ position: 'fixed', bottom, height, transform: arriving ? 'translateY(100%)' : undefined }} />
}

let host: HTMLElement
let root: Root

const page = (bars: ReactNode) =>
  act(async () =>
    root.render(
      <>
        <main className="mantine-AppShell-main">
          <p />
        </main>
        {bars}
      </>,
    ),
  )
const edgeOf = (selector: string) =>
  document.querySelector<HTMLElement>(selector)!.style.getPropertyValue('--page-bottom-edge')

beforeEach(() => {
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
})

test('the page keeps clear of the tallest thing at the bottom', async () => {
  const small = <Bar key="a" owner="a" height={48} bottom={16} />
  await page(small)
  expect(edgeOf('main')).toBe('64px')
  expect(edgeOf('p')).toBe('')

  await page([small, <Bar key="b" owner="b" height={80} />])
  expect(edgeOf('main')).toBe('80px')

  await page(small)
  expect(edgeOf('main')).toBe('64px')

  await page(null)
  expect(edgeOf('main')).toBe('')
})

test('a bar that grows takes the page along, and one sliding in counts where it will stand', async () => {
  await page(<Bar owner="a" height={48} arriving />)
  expect(edgeOf('main')).toBe('48px')
  await page(<Bar owner="a" height={96} arriving />)
  await vi.waitFor(() => expect(edgeOf('main')).toBe('96px'))
})

test('a reader that arrives later keeps clear too, until the bar goes', async () => {
  await page(<Bar owner="a" height={48} />)
  const toasts = document.createElement('ol')
  toasts.className = 'maki-toaster'
  document.body.append(toasts)
  await vi.waitFor(() => expect(edgeOf('.maki-toaster')).toBe('48px'))

  await page(null)
  expect(edgeOf('.maki-toaster')).toBe('')
  toasts.remove()
})

test('a bar that is not shown covers nothing', async () => {
  await page(<Bar owner="a" height={0} bottom={16} />)
  expect(edgeOf('main')).toBe('')
})

test('the top edge is read in pixels, and is 0 where nothing sets it', () => {
  expect(pageTopEdge(host)).toBe(0)
  host.style.setProperty('--page-top-edge', '106px')
  expect(pageTopEdge(host)).toBe(106)
})
