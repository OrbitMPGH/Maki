import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import type { Row } from './rows'

let rows: Row[] = []
vi.mock('./useRows', () => ({
  useRows: () => ({ rows, unsettled: false, seriesPhase: 'ready', seriesQuery: {}, marks: [], library: [] }),
}))
vi.mock('./PaletteRows', () => ({ PaletteRows: () => null }))
vi.mock('./PaletteFoot', () => ({ PaletteFoot: () => null }))
vi.mock('../../theme-context', () => ({ useThemeChoice: () => ({ background: '', backgrounds: [], setBackground: vi.fn(), previewBackground: vi.fn() }) }))
vi.mock('../../api/ratings', () => ({ useRatingFormat: () => ({ precision: 1 }) }))

import { PaletteBody, type PaletteBodyProps } from './PaletteBody'

const pressed = vi.fn()
const row = (key: string, look: 'waiting' | 'line') =>
  ({ key, look, title: key, section: null, parts: [{ id: 'open', label: key, does: 'do', press: { act: () => pressed(key) } }] }) as unknown as Row

const props = {
  navItems: [], waiting: {}, opened: true, startWith: 'salt', phone: false, doer: {}, busy: null, failure: null,
  work: vi.fn(), forgetFailure: vi.fn(), go: vi.fn(), openTitle: vi.fn(), onClose: vi.fn(),
} as unknown as PaletteBodyProps

let root: Root
let host: HTMLElement
const draw = (next: Row[]) => {
  rows = next
  return act(async () =>
    root.render(
      <I18nProvider i18n={i18n}>
        <MantineProvider>
          <PaletteBody {...props} />
        </MantineProvider>
      </I18nProvider>,
    ),
  )
}
const key = (name: string) =>
  act(async () => host.querySelector('input')!.dispatchEvent(new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true })))

beforeEach(() => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  pressed.mockClear()
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
})

it('does what Enter was pressed on once it is known', async () => {
  await draw([row('a', 'waiting'), row('b', 'line')])
  await key('Enter')
  expect(pressed).not.toHaveBeenCalled()
  await draw([row('a', 'line'), row('b', 'line')])
  expect(pressed).toHaveBeenCalledExactlyOnceWith('a')
})

it('drops a waiting Enter when another row is chosen meanwhile', async () => {
  await draw([row('a', 'waiting'), row('b', 'line')])
  await key('Enter')
  await key('ArrowDown')
  await draw([row('a', 'line'), row('b', 'line')])
  expect(pressed).not.toHaveBeenCalled()
})
