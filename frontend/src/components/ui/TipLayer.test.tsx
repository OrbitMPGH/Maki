import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { TipLayer } from './TipLayer'
import { tipStore } from './tipStore'

let root: Root
let host: HTMLElement

beforeEach(async () => {
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  await act(async () =>
    root.render(
      <>
        <input aria-label="Search" />
        <span data-tip="Not focusable" id="plain">A</span>
        <span data-tip="Focusable" id="focusable" tabIndex={0}>B</span>
        <TipLayer />
      </>,
    ),
  )
})

afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
})

const tip = () => document.querySelector<HTMLElement>('#tip-layer[data-open] .tip-body:not([data-leaving])')?.textContent ?? null
const field = () => host.querySelector('input')!
const badge = (id: string) => host.querySelector<HTMLElement>(`#${id}`)!

/** The browser moves focus after the finger lifts, from the field to the badge or to nothing. */
const tap = (el: HTMLElement) =>
  act(async () => {
    el.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, pointerType: 'touch' }))
    el.dispatchEvent(new PointerEvent('pointerup', { bubbles: true, pointerType: 'touch' }))
    if (el.tabIndex >= 0) el.focus()
    else field().blur()
    el.click()
  })

it('keeps the tip a tap opened when the tap takes focus from a field', async () => {
  await act(async () => field().focus())
  await tap(badge('plain'))
  expect(document.activeElement).toBe(document.body)
  expect(tip()).toBe('Not focusable')

  await act(async () => field().focus())
  await tap(badge('focusable'))
  expect(document.activeElement).toBe(badge('focusable'))
  expect(tip()).toBe('Focusable')
})

it('closes a tapped tip on a second tap, and when keyboard focus goes elsewhere', async () => {
  await tap(badge('plain'))
  await tap(badge('plain'))
  expect(tip()).toBeNull()

  await tap(badge('plain'))
  expect(tip()).toBe('Not focusable')
  await act(async () => field().focus())
  expect(tip()).toBeNull()
})

it('gives Escape to the tip on the focused control before a window hears of it', async () => {
  const heard = vi.fn()
  window.addEventListener('keydown', heard, { capture: true })
  const escape = () => act(async () => badge('focusable').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })))
  await act(async () => {
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Tab' }))
    badge('focusable').focus({ focusVisible: true } as FocusOptions)
  })
  await vi.waitFor(() => expect(tip()).toBe('Focusable'))
  heard.mockClear()
  await escape()
  expect(tip()).toBeNull()
  expect(heard).not.toHaveBeenCalled()
  await escape()
  expect(heard).toHaveBeenCalledTimes(1)
  window.removeEventListener('keydown', heard, { capture: true })
})

it('clears hidden bubble content after the warm-morph window so closed targets are not retained', async () => {
  await tap(badge('plain'))
  expect(tip()).toBe('Not focusable')
  await tap(badge('plain'))
  expect(tip()).toBeNull()

  await act(async () => {
    await new Promise((resolve) => window.setTimeout(resolve, 350))
  })
  expect(document.querySelector('#tip-layer .tip-body')).toBeNull()
})

it('keeps bubble content mounted for fade-out when a tooltip target unmounts via drop()', async () => {
  const key = 'test-drop-fade'
  tipStore.set(key, {
    label: 'Unmounting tip',
    hover: true,
    focus: true,
    touch: true,
    side: 'top',
    openDelay: 0,
    describedAtRest: false,
  })
  await act(async () => {
    tipStore.force(key, badge('plain'))
  })
  expect(tip()).toBe('Unmounting tip')

  await act(async () => {
    tipStore.delete(key)
  })
  // Bubble is closed (data-open removed) but still holds its content during the 300 ms fade-out.
  expect(tip()).toBeNull()
  expect(document.querySelector('#tip-layer .tip-body')?.textContent).toBe('Unmounting tip')

  await act(async () => {
    await new Promise((resolve) => window.setTimeout(resolve, 350))
  })
  expect(document.querySelector('#tip-layer .tip-body')).toBeNull()
})
