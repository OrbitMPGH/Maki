import { act, createRef } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const list = vi.hoisted(() => ({ saved: false, toggle: vi.fn(async () => true) }))
vi.mock('./shortlistActions', () => ({ useShortlistToggle: () => ({ saved: list.saved, usable: true, toggle: list.toggle }) }))
const notForMe = vi.hoisted(() => vi.fn())
vi.mock('./feedbackActions', () => ({ useNotForMe: () => notForMe }))
const navigate = vi.hoisted(() => vi.fn())
vi.mock('react-router-dom', async (original) => ({ ...(await original<object>()), useNavigate: () => navigate }))
vi.mock('../../lib/a11yPrefs', async (original) => ({ ...(await original<object>()), reduceMotion: () => false }))

import type { ShortlistSource } from '../../api/shortlist'
import { PreviewEnd } from './PreviewEnd'
import type { AddOutcome, AddToLibrary } from './useAddToLibrary'

const calls = { leave: vi.fn(), back: vi.fn(), stay: vi.fn() }
const rail: ShortlistSource = { savedFrom: 'rail:trending' }
let host: HTMLElement
let root: Root
let outcome: AddOutcome
let flow: AddToLibrary

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'performance'] })
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  for (const spy of [list.toggle, notForMe, navigate, ...Object.values(calls)]) spy.mockClear()
  list.saved = false
  outcome = 'added'
  flow = { canAdd: true, adding: false, seriesId: null, addedSeriesId: null, add: vi.fn(async () => outcome) } as unknown as AddToLibrary
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
  vi.useRealTimers()
})

async function show(change: Partial<AddToLibrary> = {}, shortlistSource: ShortlistSource | null = rail) {
  flow = { ...flow, ...change }
  await act(async () =>
    root.render(
      <I18nProvider i18n={i18n}>
        <MantineProvider>
          <PreviewEnd
            providerId="5"
            title="A title"
            coverUrl="/c.jpg"
            coverRef={createRef()}
            add={flow}
            shortlistSource={shortlistSource}
            onLeave={calls.leave}
            onBackToSeries={calls.back}
            onStay={calls.stay}
          />
        </MantineProvider>
      </I18nProvider>,
    ),
  )
}
const wait = (ms: number) => act(async () => void vi.advanceTimersByTime(ms))
/** Past the moment in which a press still belongs to the last page. */
async function open(change?: Partial<AddToLibrary>, source?: ShortlistSource | null) {
  await show(change, source)
  await wait(500)
}
const names = () => [...host.querySelectorAll('button')].filter((b) => !b.inert).map((b) => b.textContent)
const button = (name: string) => [...host.querySelectorAll('button')].find((b) => b.textContent === name)!
const press = (name: string) => act(async () => button(name).click())

it('offers whoever may add the library, the shortlist and a no', async () => {
  await open()
  expect(names()).toEqual(['Add to library', 'Shortlist', 'Not for me', 'Back to the series', 'Stay here'])
  expect(document.activeElement).toBe(button('Add to library'))
})

it('takes someone who may only ask to the form in the window', async () => {
  await open({ canAdd: false })
  expect(names()).toEqual(['Request', 'Shortlist', 'Not for me', 'Back to the series', 'Stay here'])
  await press('Request')
  expect(calls.back).toHaveBeenCalledOnce()
  expect(flow.add).not.toHaveBeenCalled()
})

it('says it was added, then leads to the series', async () => {
  await open()
  await press('Add to library')
  expect(flow.add).toHaveBeenCalledOnce()
  expect(calls.back).not.toHaveBeenCalled()
  await show({ seriesId: 70, addedSeriesId: 70 })
  expect(names()).toEqual(['Added', 'Back to the series', 'Stay here'])
  await wait(700)
  expect(names()).toEqual(['Go to series', 'Back to the series', 'Stay here'])
  await press('Go to series')
  expect(calls.leave).toHaveBeenCalledOnce()
  expect(navigate).toHaveBeenCalledWith('/series/70')
})

it.each(['skipped', 'archived', 'failed'] as const)('goes back to the window when the add is %s', async (answer) => {
  outcome = answer
  await open()
  await press('Add to library')
  expect(calls.back).toHaveBeenCalledOnce()
})

it('keeps the focus on the main button once the add is through', async () => {
  await open()
  await show({ adding: true })
  ;(document.activeElement as HTMLElement).blur()
  await show({ adding: false, seriesId: 70, addedSeriesId: 70 })
  expect(document.activeElement).toBe(button('Added'))
})

it('saves, says so, and closes', async () => {
  await open()
  await press('Shortlist')
  expect(list.toggle).toHaveBeenCalledOnce()
  expect(calls.leave).not.toHaveBeenCalled()
  await wait(700)
  expect(calls.leave).toHaveBeenCalledOnce()
})

it('stays when the save is refused', async () => {
  list.toggle.mockResolvedValueOnce(false)
  await open()
  await press('Shortlist')
  await wait(700)
  expect(calls.leave).not.toHaveBeenCalled()
})

it('stays when a title is taken off the shortlist', async () => {
  list.saved = true
  list.toggle.mockResolvedValueOnce(false)
  await open()
  await press('Shortlisted')
  await wait(700)
  expect(list.toggle).toHaveBeenCalledOnce()
  expect(calls.leave).not.toHaveBeenCalled()
})

it('hides the title and closes at once', async () => {
  await open()
  await press('Not for me')
  expect(notForMe).toHaveBeenCalledWith({ id: 5, title: 'A title', cover: '/c.jpg' })
  expect(calls.leave).toHaveBeenCalledOnce()
})

it('has no shortlist button for a title from the shortlist', async () => {
  await open({}, null)
  expect(names()).toEqual(['Add to library', 'Not for me', 'Back to the series', 'Stay here'])
})

it('takes no press that was meant for the last page', async () => {
  await show()
  // Fast taps that go on past the last page each keep the next one out.
  for (let tap = 0; tap < 6; tap++) {
    await press('Not for me')
    await wait(150)
  }
  expect(notForMe).not.toHaveBeenCalled()
  await wait(500)
  const held = new KeyboardEvent('keydown', { key: 'Enter', repeat: true, bubbles: true, cancelable: true })
  await act(async () => void button('Add to library').dispatchEvent(held))
  expect(held.defaultPrevented).toBe(true)
  const fresh = new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })
  await act(async () => void button('Add to library').dispatchEvent(fresh))
  expect(fresh.defaultPrevented).toBe(false)
})
