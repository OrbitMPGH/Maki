import { act, Activity, lazy, useEffect, useState, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { I18nProvider } from '@lingui/react'
import { MantineProvider, Portal } from '@mantine/core'
import { MemoryRouter, useSearchParams } from 'react-router-dom'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { TAB_SHOWN, useTabState, whenTabShown } from '../../lib/tabStage'
import { TabStage } from './TabStage'

let motionless = false
vi.mock('../../lib/a11yPrefs', async (original) => ({ ...(await original<object>()), reduceMotion: () => motionless }))

/** The fades that run, ended by hand. */
let fades: { el: HTMLElement; to: unknown; end: () => void }[] = []
const finish = () => act(async () => fades.splice(0).forEach((fade) => fade.end()))

let root: Root
let host: HTMLElement
const show = (node: ReactNode) =>
  act(async () =>
    root.render(
      <I18nProvider i18n={i18n}>
        <MantineProvider>{node}</MantineProvider>
      </I18nProvider>,
    ),
  )
const wait = (ms: number) => act(async () => vi.advanceTimersByTimeAsync(ms))
/** Every body on the page as `name:state`, in the order of the document. */
const bodies = () =>
  [...host.querySelectorAll<HTMLElement>('[data-tab-body]')].map(
    (body) => `${body.textContent}:${body.hidden ? 'kept' : body.dataset.tabBody}`,
  )

beforeEach(() => {
  vi.useFakeTimers()
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  motionless = false
  fades = []
  HTMLElement.prototype.animate = function (this: HTMLElement, frames: unknown) {
    let end = () => {}
    const finished = new Promise<void>((resolve) => (end = resolve))
    fades.push({ el: this, to: (frames as { opacity: unknown[] }).opacity.at(-1), end })
    return { finished, cancel: end } as unknown as Animation
  }
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
  Reflect.deleteProperty(HTMLElement.prototype, 'animate')
  vi.useRealTimers()
  vi.restoreAllMocks()
})

let load: Record<string, () => void> = {}
/** Placeholders until `load[name]()`. */
function Slow({ name }: { name: string }) {
  const [ready, setReady] = useState(false)
  useEffect(() => {
    load[name] = () => setReady(true)
  }, [name])
  return ready ? <p>{name}</p> : <p aria-busy>{name} soon</p>
}

it('lets the old body stand beside the new one until both fades are done', async () => {
  await show(<TabStage value="a"><p>a</p></TabStage>)
  expect(fades).toHaveLength(0)
  await show(<TabStage value="b"><p>b</p></TabStage>)
  expect(bodies()).toEqual(['b:here', 'a:gone'])
  expect(fades.map((fade) => [fade.el.textContent, fade.to])).toEqual([['b', 1], ['a', 0]])
  const old = host.querySelector('[data-tab-body="gone"]')!
  expect(old).toHaveProperty('inert', true)
  expect(old.getAttribute('aria-hidden')).toBe('true')
  await finish()
  expect(bodies()).toEqual(['b:here'])
})

it('keeps the old body in sight while the new one has only placeholders', async () => {
  await show(<TabStage value="a"><p>a</p></TabStage>)
  await show(<TabStage value="b"><Slow name="b" /></TabStage>)
  expect(bodies()).toEqual(['b soon:coming', 'a:gone'])
  await wait(100)
  expect(fades).toHaveLength(0)
  await act(async () => load.b())
  await wait(0)
  expect(bodies()).toEqual(['b:here', 'a:gone'])
  expect(fades).toHaveLength(2)
})

it('shows the placeholders after 200 ms', async () => {
  await show(<TabStage value="a"><p>a</p></TabStage>)
  await show(<TabStage value="b"><Slow name="b" /></TabStage>)
  await wait(199)
  expect(bodies()[0]).toBe('b soon:coming')
  await wait(1)
  expect(bodies()[0]).toBe('b soon:here')
})

it('waits for a chunk', async () => {
  let arrive = (_: { default: () => ReactNode }) => {}
  const Chunk = lazy(() => new Promise<{ default: () => ReactNode }>((resolve) => (arrive = resolve)))
  await show(<TabStage value="a"><p>a</p></TabStage>)
  await show(<TabStage value="b"><Chunk /></TabStage>)
  expect(bodies()).toEqual([':coming', 'a:gone'])
  await act(async () => arrive({ default: () => <p>b</p> }))
  await wait(0)
  expect(bodies()).toEqual(['b:here', 'a:gone'])
})

it('lets the last press win, and drops the one in between', async () => {
  await show(<TabStage value="a"><p>a</p></TabStage>)
  await show(<TabStage value="b"><Slow name="b" /></TabStage>)
  await show(<TabStage value="c"><p>c</p></TabStage>)
  expect(bodies()).toEqual(['c:here', 'a:gone'])
  await finish()
  expect(bodies()).toEqual(['c:here'])
})

it('goes back to the old body while the new one still waits, without a fade', async () => {
  await show(<TabStage value="a"><p>a</p></TabStage>)
  const body = host.querySelector('p')
  await show(<TabStage value="b"><Slow name="b" /></TabStage>)
  await show(<TabStage value="a"><p>a</p></TabStage>)
  expect(bodies()).toEqual(['a:here'])
  expect(host.querySelector('p')).toBe(body)
  expect(fades).toHaveLength(0)
})

it('clears three quick presses', async () => {
  await show(<TabStage value="a"><p>a</p></TabStage>)
  await show(<TabStage value="b"><p>b</p></TabStage>)
  await show(<TabStage value="c"><p>c</p></TabStage>)
  await show(<TabStage value="a"><p>a</p></TabStage>)
  expect(bodies()[0]).toBe('a:here')
  expect(bodies().filter((body) => body.startsWith('a'))).toHaveLength(1)
  await finish()
  expect(bodies()).toEqual(['a:here'])
})

it('swaps at once with reduced motion, and still never shows nothing', async () => {
  motionless = true
  await show(<TabStage value="a"><p>a</p></TabStage>)
  await show(<TabStage value="b"><Slow name="b" /></TabStage>)
  expect(bodies()).toEqual(['b soon:coming', 'a:gone'])
  await act(async () => load.b())
  await wait(0)
  expect(bodies()).toEqual(['b:here'])
  expect(fades).toHaveLength(0)
})

it('shows that a tab failed, and opens the next one', async () => {
  vi.spyOn(console, 'error').mockImplementation(() => {})
  const Broken = (): ReactNode => {
    throw new Error('no')
  }
  await show(<TabStage value="a"><p>a</p></TabStage>)
  await show(<TabStage value="b"><Broken /></TabStage>)
  await finish()
  expect(host.textContent).toContain("Couldn't load this section")
  await show(<TabStage value="a"><p>a</p></TabStage>)
  await finish()
  expect(bodies()).toEqual(['a:here'])
})

it("doesn't draw the old body again, nor lets it follow the address", async () => {
  const drawn = vi.fn()
  function Reads() {
    const [params, setParams] = useSearchParams()
    drawn(params.get('of'))
    return <button onClick={() => setParams({ of: 'b' })}>go</button>
  }
  function Page() {
    const [params] = useSearchParams()
    const tab = params.get('of') ?? 'a'
    return <TabStage value={tab}>{tab === 'a' ? <Reads /> : <p>b</p>}</TabStage>
  }
  await show(<MemoryRouter><Page /></MemoryRouter>)
  await act(async () => host.querySelector('button')!.click())
  expect(bodies()).toEqual(['b:here', 'go:gone'])
  expect(drawn).toHaveBeenCalledTimes(1)
})

it('tells a body whether it is on show', async () => {
  const seen: string[] = []
  function Says({ name }: { name: string }) {
    seen.push(`${name} ${useTabState()}`)
    return <p>{name}</p>
  }
  await show(<TabStage value="a"><Says name="a" /></TabStage>)
  await show(<TabStage value="b"><Says name="b" /></TabStage>)
  expect(seen.filter((said) => said.startsWith('a'))).toEqual(['a here', 'a gone'])
  expect(seen.filter((said) => said.startsWith('b'))).toEqual(['b coming', 'b here'])
})

it('says when a tab is on show, and only for the tab that got there', async () => {
  const shown: string[] = []
  host.addEventListener(TAB_SHOWN, (event) => shown.push((event as CustomEvent<string>).detail))
  const onShown = vi.fn()
  await show(<TabStage value="a" onShown={onShown}><p>a</p></TabStage>)
  await show(<TabStage value="b" onShown={onShown}><Slow name="b" /></TabStage>)
  const went: string[] = []
  whenTabShown(host.querySelector('[data-tab-body="coming"] p')!, () => went.push('b'))
  await show(<TabStage value="c" onShown={onShown}><p>c</p></TabStage>)
  whenTabShown(host.querySelector('p')!, () => went.push('c'))
  expect(shown).toEqual(['a', 'c'])
  expect(onShown.mock.calls).toEqual([['c']])
  expect(went).toEqual(['c'])
})

it('keeps what was typed in a body with `keep`, and forgets it without', async () => {
  for (const keep of [true, false]) {
    await show(<TabStage key={String(keep)} keep={keep} value="a"><input /></TabStage>)
    host.querySelector('input')!.value = 'typed'
    await show(<TabStage key={String(keep)} keep={keep} value="b"><p>b</p></TabStage>)
    await finish()
    expect(bodies()).toEqual(keep ? ['b:here', ':kept'] : ['b:here'])
    await show(<TabStage key={String(keep)} keep={keep} value="a"><input /></TabStage>)
    await wait(200)
    await finish()
    expect(host.querySelector<HTMLInputElement>('[data-tab-body="here"] input')!.value).toBe(keep ? 'typed' : '')
  }
})

it('is at rest when a kept page comes back', async () => {
  const page = (mode: 'visible' | 'hidden', tab: string) => (
    <Activity mode={mode}>
      <TabStage value={tab}>
        <p>{tab}</p>
      </TabStage>
    </Activity>
  )
  await show(page('visible', 'a'))
  await show(page('visible', 'b'))
  await show(page('hidden', 'b'))
  fades = []
  await show(page('visible', 'b'))
  expect(bodies()).toEqual(['b:here'])
  expect(fades).toHaveLength(0)
})

it('hides what a kept body drew outside itself along with it', async () => {
  const tabs = (value: string) => (
    <TabStage value={value} keep>
      <div>
        {value}
        {value === 'a' && <Portal>window of a</Portal>}
      </div>
    </TabStage>
  )
  await show(tabs('a'))
  const drawn = () => [...document.body.children].find((el) => el !== host && el.textContent === 'window of a')
  expect(drawn()!.getClientRects()).not.toHaveLength(0)
  await show(tabs('b'))
  await finish()
  expect(drawn()?.getClientRects() ?? []).toHaveLength(0)
  await show(tabs('a'))
  await finish()
  expect(drawn()!.getClientRects()).not.toHaveLength(0)
})

it('holds opacity 0 before cancelling fade-out animations and clears it when a kept body returns', async () => {
  await show(<TabStage value="a" keep><p>a</p></TabStage>)
  await show(<TabStage value="b" keep><p>b</p></TabStage>)
  const old = host.querySelector<HTMLElement>('[data-tab-body="gone"]')!
  expect(old.textContent).toBe('a')
  await finish()
  expect(old.style.opacity).toBe('0')

  await show(<TabStage value="a" keep><p>a</p></TabStage>)
  await finish()
  const active = host.querySelector<HTMLElement>('[data-tab-body="here"]')!
  expect(active.textContent).toBe('a')
  expect(active.style.opacity).toBe('')
})
