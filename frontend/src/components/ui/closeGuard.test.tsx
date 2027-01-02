import { act, useState, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider, Popover } from '@mantine/core'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { page } from 'vitest/browser'
import { i18n } from '../../i18n'
import type { CloseReason } from './closeGuard'
import { Modal, type ModalProps } from './Modal'
import { SearchInput } from './SearchInput'
import { leaveWindows, workAtRisk } from './unsavedWindows'

let host: HTMLElement
let root: Root

const settle = (ms = 40) => act(async () => new Promise((resolve) => setTimeout(resolve, ms)))
const show = async (node: ReactNode) => {
  await act(async () => {
    root.render(
      <MantineProvider env="test">
        <I18nProvider i18n={i18n}>{node}</I18nProvider>
      </MantineProvider>,
    )
  })
  await settle()
}

beforeEach(async () => {
  await page.viewport(390, 844)
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  await settle()
  host.remove()
})

const field = () => document.querySelector<HTMLInputElement>('[data-testid="name"]')!
const button = (name: string) => [...document.querySelectorAll('button')].find((b) => b.textContent === name)
const isOpen = (title: string) => [...document.querySelectorAll('[role="dialog"]')].some((d) => d.textContent?.includes(title))
const asks = () => isOpen('Discard what you typed?') || isOpen('Discard changes?')

async function type(el: HTMLInputElement, value: string) {
  await act(async () => {
    el.focus()
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(el, value)
    el.dispatchEvent(new Event('input', { bubbles: true }))
  })
}

const press = (el: Element) =>
  act(async () => {
    el.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }))
    el.dispatchEvent(new MouseEvent('click', { bubbles: true }))
  })

const WAYS: Record<CloseReason, () => Promise<void>> = {
  async swipe() {
    const grip = document.querySelector('.sheet-grip')!
    const send = (kind: string, clientY: number) =>
      act(async () => {
        const touch = { bubbles: true, pointerId: 1, pointerType: 'touch', isPrimary: true, clientX: 200, clientY }
        grip.dispatchEvent(new PointerEvent(kind, touch))
      })
    await send('pointerdown', 100)
    for (const y of [120, 400, 1400]) await send('pointermove', y)
    await send('pointerup', 1400)
  },
  outside: () => press(document.querySelector('.mantine-Modal-overlay')!),
  escape: () =>
    act(async () => {
      ;(document.activeElement ?? document.body).dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    }),
  back: () => act(async () => window.history.back()),
  button: () => press(document.querySelector('.mantine-Modal-close')!),
}
const go = async (way: CloseReason) => {
  await WAYS[way]()
  await settle(100)
}

function Form({ onClose, start = '', children, ...props }: Partial<ModalProps> & { start?: string }) {
  const [opened, setOpened] = useState(true)
  const [name, setName] = useState(start)
  const close = () => {
    onClose?.()
    setOpened(false)
  }
  return (
    <Modal title="New goal" closeButtonProps={{ 'aria-label': 'Close' }} {...props} opened={opened} onClose={close}>
      <input data-testid="name" type="text" value={name} onChange={(e) => setName(e.currentTarget.value)} />
      {children}
      <button type="button" onClick={close}>
        Cancel
      </button>
    </Modal>
  )
}

describe('closing a window with typed text', () => {
  it.each(Object.keys(WAYS) as CloseReason[])('keeps a typed name when the question is answered with Keep editing: %s', async (way) => {
    const onClose = vi.fn()
    await show(<Form onClose={onClose} />)
    await type(field(), 'Read more in May')
    await go(way)
    expect(isOpen('Discard what you typed?')).toBe(true)

    await press(button('Keep editing')!)
    await settle()
    expect(asks()).toBe(false)
    expect(onClose).not.toHaveBeenCalled()
    expect(field().value).toBe('Read more in May')
    expect(document.activeElement).toBe(field())
    expect(document.querySelector<HTMLElement>('.mantine-Modal-content')!.style.translate).toBe('')
  })

  it.each(Object.keys(WAYS) as CloseReason[])('closes once on Discard: %s', async (way) => {
    const onClose = vi.fn()
    await show(<Form onClose={onClose} />)
    await type(field(), 'Read more in May')
    await go(way)
    await press(button('Discard')!)
    await settle(100)
    expect(onClose).toHaveBeenCalledTimes(1)
    expect(isOpen('New goal')).toBe(false)
    expect((window.history.state as { modal?: string } | null)?.modal).toBeUndefined()
  })

  it("closes by the window's own Cancel without a question", async () => {
    const onClose = vi.fn()
    await show(<Form onClose={onClose} />)
    await type(field(), 'Read more in May')
    await press(button('Cancel')!)
    await settle()
    expect(asks()).toBe(false)
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('asks nothing once the text is what it was', async () => {
    const onClose = vi.fn()
    await show(<Form onClose={onClose} start="May" />)
    await type(field(), 'May and June')
    await type(field(), 'May')
    await go('escape')
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('asks nothing for a search', async () => {
    const onClose = vi.fn()
    await show(
      <Form onClose={onClose}>
        <SearchInput value="salt" onChange={() => {}} onClear={() => {}} aria-label="Search series" />
      </Form>,
    )
    const search = document.querySelector<HTMLInputElement>('[aria-label="Search series"]')!
    await type(search, 'salt cartographer')
    await go('button')
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('asks nothing for a filled field that was only focused', async () => {
    const onClose = vi.fn()
    await show(<Form onClose={onClose} start="May" />)
    await act(async () => field().focus())
    await go('outside')
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('asks nothing with dirty={false}, whatever was typed', async () => {
    const onClose = vi.fn()
    await show(<Form onClose={onClose} dirty={false} />)
    await type(field(), 'Read more in May')
    await go('swipe')
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('asks with dirty, though nothing was typed', async () => {
    const onClose = vi.fn()
    await show(<Form onClose={onClose} dirty />)
    await go('back')
    expect(isOpen('Discard changes?')).toBe(true)
    expect(onClose).not.toHaveBeenCalled()
  })

  it.each(['swipe', 'outside', 'back'] as const)('stays open without a question when it refuses a press outside: %s', async (way) => {
    const onClose = vi.fn()
    await show(<Form onClose={onClose} closeOnClickOutside={false} />)
    await go(way)
    expect(onClose).not.toHaveBeenCalled()
    expect(asks()).toBe(false)
    expect(isOpen('New goal')).toBe(true)
  })

  it('asks on Back in a wide window too, and leaves the history alone until there is something to lose', async () => {
    await page.viewport(1280, 800)
    const entry = () => (window.history.state as { modal?: string } | null)?.modal
    const onClose = vi.fn()
    await show(<Form onClose={onClose} />)
    expect(entry()).toBeUndefined()
    await type(field(), 'Read more in May')
    await settle()
    expect(entry()).toBeDefined()

    await go('back')
    expect(isOpen('Discard what you typed?')).toBe(true)
    await press(button('Keep editing')!)
    await settle()
    expect(field().value).toBe('Read more in May')

    await type(field(), '')
    await settle(100)
    expect(entry()).toBeUndefined()
    expect(onClose).not.toHaveBeenCalled()
  })

  it('asks nothing when a saved form closes itself', async () => {
    const onClose = vi.fn()
    const form = (opened: boolean) => (
      <Modal opened={opened} onClose={onClose} title="New goal">
        <input data-testid="name" type="text" />
      </Modal>
    )
    await show(form(true))
    await type(field(), 'Read more in May')
    await show(form(false))
    expect(asks()).toBe(false)
    expect(isOpen('New goal')).toBe(false)
    expect(onClose).not.toHaveBeenCalled()
  })

  it('asks for the upper of two windows and leaves the lower one alone', async () => {
    const lower = vi.fn()
    const upper = vi.fn()
    await show(
      <>
        <Modal opened onClose={lower} title="Rules">
          Lower
        </Modal>
        <Form onClose={upper} />
      </>,
    )
    await type(field(), 'Read more in May')
    await go('escape')
    expect(isOpen('Discard what you typed?')).toBe(true)
    await press(button('Discard')!)
    await settle()
    expect(upper).toHaveBeenCalledTimes(1)
    expect(lower).not.toHaveBeenCalled()
  })
})

describe('what lies over a window', () => {
  it('closes a panel opened from it first, with the focus still on the button', async () => {
    const onClose = vi.fn()
    await show(
      <Form onClose={onClose}>
        <Popover>
          <Popover.Target>
            <button type="button">Colour</button>
          </Popover.Target>
          <Popover.Dropdown>Pick one</Popover.Dropdown>
        </Popover>
      </Form>,
    )
    await press(button('Colour')!)
    await settle()
    button('Colour')!.focus()
    expect(isOpen('Pick one')).toBe(true)
    await go('escape')
    expect(button('Colour')!.getAttribute('aria-expanded')).toBe('false')
    expect(onClose).not.toHaveBeenCalled()
    await go('escape')
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('asks about typed text before a page change from the search takes the window along', async () => {
    const onClose = vi.fn()
    const leave = vi.fn()
    await show(<Form onClose={onClose} />)
    expect(workAtRisk()).toBe(false)
    await type(field(), 'Read more in May')
    expect(workAtRisk()).toBe(true)

    await act(async () => leaveWindows(leave))
    await settle()
    expect(isOpen('Discard what you typed?')).toBe(true)
    await press(button('Keep editing')!)
    await settle()
    expect(leave).not.toHaveBeenCalled()
    expect(field().value).toBe('Read more in May')

    await act(async () => leaveWindows(leave))
    await settle()
    await press(button('Discard')!)
    await settle()
    expect(onClose).toHaveBeenCalledTimes(1)
    expect(leave).toHaveBeenCalledTimes(1)
  })
})
