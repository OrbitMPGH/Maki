import '../theme.css'
import { MantineProvider } from '@mantine/core'
import { i18n } from '@lingui/core'
import { I18nProvider } from '@lingui/react'
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { usePhoneSheet } from './phoneSheets'
import { AppToaster, notifications } from './toast'

let root: Root
let host: HTMLElement

function Sheet({ open }: { open: boolean }) {
  usePhoneSheet(open)
  return null
}

async function draw(open: boolean, second = false) {
  await act(async () =>
    root.render(
      <I18nProvider i18n={i18n}>
        <MantineProvider>
          <Sheet open={open} />
          <Sheet open={second} />
          <AppToaster />
        </MantineProvider>
      </I18nProvider>,
    ),
  )
}

/** Sonner closes a toast two frames later, which aren't faked, and a timer after them. */
const pass = (ms: number) =>
  act(async () => {
    await vi.advanceTimersByTimeAsync(ms)
    await new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done)))
    await vi.advanceTimersByTimeAsync(5)
  })
const toastOf = (text: string) =>
  [...document.querySelectorAll<HTMLElement>('.maki-toast')].find((el) => el.textContent?.includes(text))
const behind = (text: string) => toastOf(text)?.hasAttribute('data-behind')
const side = (text: string) => toastOf(text)?.closest('[data-y-position]')?.getAttribute('data-y-position')

beforeEach(async () => {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'performance', 'Date'] })
  ;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
  await draw(false)
})

afterEach(async () => {
  await act(async () => {
    notifications.clean()
    root.unmount()
  })
  host.remove()
  vi.useRealTimers()
})

it('hides a toast behind a sheet and gives it back the time it had left', async () => {
  const kept = vi.fn()
  const timedOut = vi.fn()
  await act(async () => {
    notifications.undo({ name: 'Dr. Stone', did: 'Rated 9/10', onKeep: kept })
    notifications.show({ message: 'Saved', onTimeout: timedOut })
  })
  await pass(4000)

  await draw(true)
  expect(behind('Rated 9/10')).toBe(true)
  expect(getComputedStyle(toastOf('Rated 9/10')!.closest('[data-sonner-toast]')!).pointerEvents).toBe('none')
  await pass(120_000)
  expect(kept).not.toHaveBeenCalled()
  expect(timedOut).not.toHaveBeenCalled()

  await draw(false)
  expect(behind('Rated 9/10')).toBe(false)
  expect(side('Rated 9/10')).toBe('bottom')
  await pass(1500)
  expect(timedOut).not.toHaveBeenCalled()
  await pass(1000)
  expect(timedOut).toHaveBeenCalledOnce()
  await pass(23_000)
  expect(kept).not.toHaveBeenCalled()
  await pass(1000)
  expect(kept).toHaveBeenCalledWith('timeout')
})

it('puts the answer to something in a sheet that stays open above the sheet', async () => {
  await draw(true)
  await act(async () => {
    notifications.show({ message: 'Could not save', color: 'var(--danger)' })
  })
  await pass(20)
  expect(behind('Could not save')).toBe(true)
  await pass(200)
  expect(behind('Could not save')).toBe(false)
  expect(side('Could not save')).toBe('top')
  // The next sheet is over it again.
  await draw(true, true)
  expect(behind('Could not save')).toBe(true)
})

it('leaves the answer in its usual place when the action closed the sheet', async () => {
  await draw(true)
  await act(async () => {
    notifications.undo({ name: 'Dr. Stone', did: 'Rated 9/10' })
  })
  await draw(false)
  await pass(200)
  expect(behind('Rated 9/10')).toBe(false)
  expect(side('Rated 9/10')).toBe('bottom')
})

it('keeps news back until the sheet is gone', async () => {
  await draw(true)
  await act(async () => {
    notifications.news({ id: 'news', title: 'Dr. Stone', news: 'Chapter 90 is ready to read', cover: null })
  })
  await pass(60_000)
  expect(behind('Chapter 90')).toBe(true)
  await draw(false)
  expect(behind('Chapter 90')).toBe(false)
})

it('keeps what nobody asked for behind the sheet', async () => {
  await draw(true)
  await act(async () => {
    notifications.show({ message: 'You reached level 12', unasked: true })
  })
  await pass(60_000)
  expect(behind('level 12')).toBe(true)
})

it('stays behind a sheet that opened after the one the answer came from', async () => {
  await draw(true)
  await act(async () => {
    notifications.show({ message: 'Series removed' })
  })
  await draw(false, true)
  await pass(200)
  expect(behind('Series removed')).toBe(true)
  await draw(false)
  expect(behind('Series removed')).toBe(false)
  expect(side('Series removed')).toBe('bottom')
})

it('comes above the sheet when a press in it joins an Undo from before', async () => {
  const rate = (name: string) =>
    act(async () => {
      notifications.undo({ name, did: 'Rated 9/10', join: { action: 'rate', did: (count) => `${count} rated` } })
    })
  await rate('Dr. Stone')
  await pass(20)
  await draw(true)
  expect(behind('Rated 9/10')).toBe(true)
  await rate('Frieren')
  await pass(200)
  expect(behind('2 rated')).toBe(false)
  expect(side('2 rated')).toBe('top')
})

it('lets no toast run out while the pointer is on one of them', async () => {
  const timedOut = vi.fn()
  await act(async () => {
    notifications.show({ message: 'First', onTimeout: () => timedOut('First') })
    notifications.show({ message: 'Second', onTimeout: () => timedOut('Second') })
  })
  const point = (type: string) =>
    act(async () => {
      toastOf('Second')!.dispatchEvent(new PointerEvent(type, { bubbles: true, relatedTarget: document.body }))
    })
  await pass(20)
  await point('pointerover')
  await pass(60_000)
  expect(timedOut).not.toHaveBeenCalled()
  await point('pointerout')
  await pass(6100)
  expect(timedOut).toHaveBeenCalledTimes(2)
})
