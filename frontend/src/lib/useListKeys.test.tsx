import { act, useRef, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { listRow, useListKeys, type ListKeysOptions, type ListPane } from './useListKeys'

let host: HTMLElement
let root: Root
const onPick = vi.fn()
const settledSeen = vi.fn()
let setKeys: (keys: string[]) => void
let setPicked: (key: string | null) => void
let step: (by: 1 | -1) => void

/** A panel as the list sees it. */
const makePane = (beside = true): ListPane => ({ beside, enter: vi.fn(), leave: vi.fn((go: () => void) => go()) })

function List({
  start,
  pane,
  ...options
}: { start: string[]; pane?: ListPane } & Partial<Pick<ListKeysOptions<string>, 'onEdge' | 'stale'>>) {
  const [keys, set] = useState(start)
  const [picked, pick] = useState<string | null>(null)
  const ref = useRef<ListPane | null>(pane ?? null)
  setKeys = set
  setPicked = pick
  const list = useListKeys<string>({
    ...options,
    keys,
    picked,
    onPick: (key) => {
      onPick(key)
      pick(key)
    },
    pane: ref,
  })
  step = list.step
  settledSeen(list.settled)
  return (
    <ul {...list.listProps}>
      {keys.map((key) => (
        <li key={key} id={key} {...listRow(key, list.rowState(key))}>
          <input type="checkbox" id={`tick-${key}`} />
          <input type="text" id={`field-${key}`} />
          <button type="button" id={`button-${key}`} />
          <span id={`text-${key}`}>{key}</span>
        </li>
      ))}
    </ul>
  )
}

const show = (props: Partial<Parameters<typeof List>[0]> = {}) => act(async () => root.render(<List start={['a', 'b', 'c']} {...props} />))
const el = (id: string) => document.getElementById(id)!
const focus = (id: string) => act(async () => el(id).focus())
const press = async (key: string, { repeat = false }: { repeat?: boolean } = {}) => {
  const event = new KeyboardEvent('keydown', { key, repeat, bubbles: true, cancelable: true })
  await act(async () => {
    document.activeElement!.dispatchEvent(event)
  })
  return event
}
const lift = (key: string) =>
  act(async () => {
    document.activeElement!.dispatchEvent(new KeyboardEvent('keyup', { key, bubbles: true }))
  })
const click = (id: string) => act(async () => el(id).click())
const current = () => document.querySelector('[aria-current]')?.id ?? null
const stops = () => [...document.querySelectorAll('[data-list-row][tabindex="0"]')].map((row) => row.id)

beforeEach(() => {
  vi.clearAllMocks()
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
})
afterEach(() => {
  act(() => root.unmount())
  host.remove()
  document.documentElement.removeAttribute('dir')
})

describe('useListKeys', () => {
  it('is one tab stop, and the pick takes the focus along', async () => {
    await show()
    expect(stops()).toEqual(['a'])
    await focus('a')
    await press('ArrowDown')
    expect(current()).toBe('b')
    expect(document.activeElement).toBe(el('b'))
    expect(stops()).toEqual(['b'])
    await press('End')
    expect(current()).toBe('c')
    await press('Home')
    expect(current()).toBe('a')
    await press('ArrowDown')
    await press('ArrowUp')
    expect(current()).toBe('a')
  })

  it('asks for the next page at the ends and picks its first or last row', async () => {
    const onEdge = vi.fn((by: 1 | -1) => setKeys(by === 1 ? ['d', 'e'] : ['a', 'b', 'c']))
    await show({ onEdge })
    await focus('a')
    await press('End')
    await press('ArrowDown')
    expect(onEdge).toHaveBeenCalledExactlyOnceWith(1)
    expect(current()).toBe('d')
    expect(document.activeElement).toBe(el('d'))
    await press('ArrowUp')
    expect(onEdge).toHaveBeenLastCalledWith(-1)
    expect(current()).toBe('c')
  })

  it('waits for the new rows, and asks once for a held key', async () => {
    const onEdge = vi.fn()
    await show({ onEdge })
    await focus('c')
    await press('ArrowDown')
    await press('ArrowDown', { repeat: true })
    expect(onEdge).toHaveBeenCalledOnce()
    await show({ onEdge, stale: true })
    await press('ArrowDown')
    expect(onEdge).toHaveBeenCalledOnce()
    await act(async () => setKeys(['d', 'e']))
    expect(current()).toBeNull()
    await show({ onEdge, stale: false })
    expect(current()).toBe('d')
    expect(document.activeElement).toBe(el('d'))
  })

  it('stays closed when the panel was closed while the next page loaded', async () => {
    await show({ onEdge: () => {} })
    await focus('c')
    await press('Enter')
    await press('ArrowDown')
    await act(async () => setPicked(null))
    await act(async () => setKeys(['d', 'e']))
    expect(current()).toBeNull()
    expect(document.activeElement).toBe(el('d'))
  })

  it('stays where it is when there is no page further on', async () => {
    await show({ onEdge: () => false })
    await focus('a')
    await press('End')
    await press('ArrowDown')
    expect(current()).toBe('c')
    await act(async () => setKeys(['c', 'd']))
    expect(current()).toBe('c')
  })

  it('loads what a held key stops on', async () => {
    await show({ start: ['a', 'b', 'c', 'd', 'e'] })
    await focus('a')
    await press('ArrowDown')
    settledSeen.mockClear()
    await press('ArrowDown', { repeat: true })
    await press('ArrowDown', { repeat: true })
    await press('ArrowDown', { repeat: true })
    expect(current()).toBe('e')
    expect(new Set(settledSeen.mock.calls.flat())).toEqual(new Set(['b']))
    await lift('ArrowDown')
    expect(settledSeen).toHaveBeenLastCalledWith('e')
  })

  it('picks with Enter, then runs the main action, and never on a held key', async () => {
    const pane = makePane()
    await show({ pane })
    await focus('b')
    await press('Enter')
    expect(current()).toBe('b')
    expect(pane.enter).not.toHaveBeenCalled()
    await press('Enter', { repeat: true })
    expect(pane.enter).not.toHaveBeenCalled()
    await press('Enter')
    expect(pane.enter).toHaveBeenCalledExactlyOnceWith('b')
  })

  it('leaves keys to a field, and Enter and Space to a checkbox or button', async () => {
    const pane = makePane()
    await show({ pane })
    await focus('field-a')
    expect((await press('ArrowDown')).defaultPrevented).toBe(false)
    await focus('button-a')
    expect((await press('Enter')).defaultPrevented).toBe(false)
    await focus('tick-b')
    expect((await press(' ')).defaultPrevented).toBe(false)
    expect((await press('Enter')).defaultPrevented).toBe(false)
    expect(onPick).not.toHaveBeenCalled()
    // The arrows go on from the row the checkbox is in.
    await press('ArrowDown')
    expect(current()).toBe('c')
    expect(document.activeElement).toBe(el('c'))
  })

  it('picks on a press beside the controls of a row', async () => {
    await show()
    await click('tick-b')
    await click('button-b')
    expect(onPick).not.toHaveBeenCalled()
    await click('text-b')
    expect(current()).toBe('b')
  })

  it('does not pick when the press marked text', async () => {
    await show()
    window.getSelection()!.selectAllChildren(el('text-b'))
    await click('text-b')
    expect(onPick).not.toHaveBeenCalled()
    window.getSelection()!.removeAllRanges()
  })

  it('works the same right to left', async () => {
    document.documentElement.dir = 'rtl'
    await show()
    await focus('a')
    await press('ArrowDown')
    expect((await press('ArrowLeft')).defaultPrevented).toBe(false)
    await press('ArrowRight')
    expect(current()).toBe('b')
    await press('End')
    expect(current()).toBe('c')
  })

  it.each([
    ['ArrowDown', 'c'],
    ['ArrowUp', 'a'],
  ])('goes on from its place when the picked row goes away: %s', async (key, next) => {
    await show()
    await focus('a')
    await press('ArrowDown')
    await act(async () => setKeys(['a', 'c']))
    expect(current()).toBeNull()
    expect(stops()).toEqual(['c'])
    expect(document.activeElement).toBe(el('c'))
    await press(key)
    expect(current()).toBe(next)
  })

  it('keeps the place of the last row when that one goes away', async () => {
    await show()
    await focus('c')
    await press('Enter')
    await act(async () => setKeys(['a', 'b']))
    expect(stops()).toEqual(['b'])
  })

  it('starts at the top of another page', async () => {
    await show()
    await focus('c')
    await press('Enter')
    await act(async () => setKeys(['d', 'e', 'f']))
    expect(stops()).toEqual(['d'])
  })

  it('leaves the row to Tab after closing', async () => {
    await show()
    await focus('b')
    await press('Enter')
    await act(async () => setPicked(null))
    expect(stops()).toEqual(['b'])
    await press('ArrowDown')
    expect(current()).toBe('c')
  })

  it('steps for the panel without taking the focus', async () => {
    await show()
    await click('text-a')
    await focus('button-a')
    await act(async () => step(1))
    expect(current()).toBe('b')
    expect(document.activeElement).toBe(el('button-a'))
  })

  it('asks the panel before it leaves a row', async () => {
    const pane = makePane()
    pane.leave = vi.fn()
    await show({ pane })
    await focus('a')
    await press('ArrowDown')
    expect(current()).toBe('b')
    await press('ArrowDown')
    expect(pane.leave).toHaveBeenCalledOnce()
    expect(current()).toBe('b')
  })

  it('only moves the focus while the panel would cover the list', async () => {
    const pane = makePane(false)
    await show({ pane })
    await focus('a')
    await press('ArrowDown')
    expect(document.activeElement).toBe(el('b'))
    expect(stops()).toEqual(['b'])
    expect(onPick).not.toHaveBeenCalled()
    await press('Enter')
    expect(onPick).toHaveBeenCalledExactlyOnceWith('b')
  })
})
