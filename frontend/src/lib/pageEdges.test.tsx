import { act, useRef, type ReactNode } from 'react'
import { flushSync } from 'react-dom'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, test, vi } from 'vitest'
import {
  pageBottomEdge,
  pageTopEdge,
  useBottomEdge,
  useBottomEdgeOwner,
  useBottomEdgePx,
  useBottomEdgeReader,
  useCoversWindow,
  usePhoneBar,
  usePhoneBarHere,
  useWindowCovered,
  type BottomEdgeOwner,
} from './pageEdges'

function Bar({
  owner,
  height,
  bottom = 0,
  arriving,
  page,
}: {
  owner: BottomEdgeOwner
  height: number
  bottom?: number
  arriving?: boolean
  page?: boolean
}) {
  const ref = useRef<HTMLDivElement>(null)
  useBottomEdge(owner, ref, { page })
  return <div ref={ref} style={{ position: 'fixed', bottom, height, transform: arriving ? 'translateY(100%)' : undefined }} />
}

function Dice() {
  const ref = useRef<HTMLDivElement>(null)
  useBottomEdgeReader(ref)
  return <div ref={ref} className="dice" />
}

function Told() {
  const selecting = useBottomEdgeOwner('selection-bar')
  return (
    <output>
      {useBottomEdgePx()} {selecting ? 'selecting' : 'browsing'} {usePhoneBar()}
    </output>
  )
}

function PhoneBar({ menuOpen }: { menuOpen: boolean }) {
  usePhoneBarHere(menuOpen)
  return null
}

let host: HTMLElement
let root: Root

const tree = (rest: ReactNode) => (
  <>
    <main className="mantine-AppShell-main">
      <p />
    </main>
    {rest}
  </>
)
const page = (rest: ReactNode) => act(async () => root.render(tree(rest)))
const edgeOf = (selector: string) =>
  document.querySelector<HTMLElement>(selector)!.style.getPropertyValue('--page-bottom-edge')
const told = () => document.querySelector('output')!.textContent

beforeEach(() => {
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
})

test('the page keeps clear of the tallest thing at the bottom, not of their sum', async () => {
  const small = <Bar key="a" owner="last-chapter" height={48} bottom={16} />
  await page(small)
  expect(edgeOf('main')).toBe('64px')
  expect(edgeOf('p')).toBe('')

  await page([small, <Bar key="b" owner="selection-bar" height={80} />])
  expect(edgeOf('main')).toBe('80px')

  await page(small)
  expect(edgeOf('main')).toBe('64px')

  await page(null)
  expect(edgeOf('main')).toBe('')
})

test('a bar that grows takes the page along, and one sliding in counts where it will stand', async () => {
  await page(<Bar owner="selection-bar" height={48} arriving />)
  expect(edgeOf('main')).toBe('48px')
  await page(<Bar owner="selection-bar" height={96} arriving />)
  await vi.waitFor(() => expect(edgeOf('main')).toBe('96px'))
})

test('what comes and goes while the page scrolls leaves its padding alone', async () => {
  const dice = <Dice key="dice" />
  await page([dice, <Bar key="a" owner="last-chapter" height={60} bottom={60} page={false} />])
  expect(edgeOf('main')).toBe('')
  expect(edgeOf('.dice')).toBe('120px')

  await page([
    dice,
    <Bar key="a" owner="last-chapter" height={60} bottom={60} page={false} />,
    <Bar key="b" owner="selection-bar" height={56} />,
  ])
  expect(edgeOf('main')).toBe('56px')
  expect(edgeOf('.dice')).toBe('120px')

  await page(dice)
  expect(edgeOf('main')).toBe('')
  expect(edgeOf('.dice')).toBe('')
})

test('a reader that arrives later has the height before it is first drawn', async () => {
  const bar = <Bar key="a" owner="selection-bar" height={48} />
  await page(bar)
  flushSync(() => root.render(tree([bar, <Dice key="dice" />])))
  expect(edgeOf('.dice')).toBe('48px')
  expect(pageBottomEdge(document.querySelector('.dice')!)).toBe(48)
})

test('those who only need to know are told', async () => {
  const output = <Told key="told" />
  await page(output)
  expect(told()).toBe('0 browsing none')
  await page([output, <Bar key="a" owner="selection-bar" height={48} bottom={8} />])
  expect(told()).toBe('56 selecting none')
  await page([output, <PhoneBar key="p" menuOpen={false} />])
  expect(told()).toBe('0 browsing bar')
  expect(document.documentElement.hasAttribute('data-phone-bar')).toBe(true)
  await page([output, <PhoneBar key="p" menuOpen />])
  expect(told()).toBe('0 browsing menu')
  await page(output)
  expect(told()).toBe('0 browsing none')
  expect(document.documentElement.hasAttribute('data-phone-bar')).toBe(false)
})

test('what lies over the bars is told, also when two do', async () => {
  const Cover = () => {
    useCoversWindow()
    return null
  }
  const Above = () => <output>{useWindowCovered() ? 'covered' : 'open'}</output>
  await page([<Above key="above" />, <Cover key="one" />, <Cover key="two" />])
  expect(host.querySelector('output')?.textContent).toBe('covered')
  await page([<Above key="above" />, <Cover key="one" />])
  expect(host.querySelector('output')?.textContent).toBe('covered')
  await page([<Above key="above" />])
  expect(host.querySelector('output')?.textContent).toBe('open')
})

test('nothing watches the document', async () => {
  const Real = window.MutationObserver
  const made = vi.fn()
  window.MutationObserver = class extends Real {
    constructor(callback: MutationCallback) {
      super(callback)
      made()
    }
  }
  try {
    await page([<Bar key="a" owner="selection-bar" height={48} />, <Dice key="dice" />])
    expect(edgeOf('.dice')).toBe('48px')
    expect(made).not.toHaveBeenCalled()
  } finally {
    window.MutationObserver = Real
  }
})

test('a bar that is not shown covers nothing', async () => {
  await page(<Bar owner="selection-bar" height={0} bottom={16} />)
  expect(edgeOf('main')).toBe('')
})

test('the top edge is read in pixels, and is 0 where nothing sets it', () => {
  expect(pageTopEdge(host)).toBe(0)
  host.style.setProperty('--page-top-edge', '106px')
  expect(pageTopEdge(host)).toBe(106)
})
