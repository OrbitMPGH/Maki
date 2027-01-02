import { act, type RefObject } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { PageBar } from './PageBar'

let root: Root
let host: HTMLElement
let watch: RefObject<HTMLElement | null>

/** The page's own tabs, `bottom` pixels from the window's top. */
function tabsAt(bottom: number, height = 40): HTMLElement {
  const el = document.createElement('div')
  Object.defineProperty(el, 'offsetHeight', { value: height })
  el.getBoundingClientRect = () => ({ height, bottom, top: bottom - height }) as DOMRect
  return el
}
const scroll = () => act(async () => void document.dispatchEvent(new Event('scroll')))
const shown = () => host.querySelector('.page-bar-box')!.hasAttribute('data-shown')
const frame = () => host.querySelector('.surface-frame')!

beforeEach(async () => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  // An observer that never says anything, which is what it did after search, read and Back.
  vi.stubGlobal('IntersectionObserver', class { observe() {} disconnect() {} })
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  watch = { current: tabsAt(400) }
  await act(async () =>
    root.render(
      <I18nProvider i18n={i18n}>
        <MantineProvider>
          <MemoryRouter>
            <div className="surface-frame" data-page-bar style={{ '--page-top-edge': '100px' } as React.CSSProperties}>
              <PageBar title="Lanterns Over Kasumi" watch={watch} />
            </div>
          </MemoryRouter>
        </MantineProvider>
      </I18nProvider>,
    ),
  )
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
  vi.unstubAllGlobals()
})

it('comes in and goes with the scroll, whatever the observer says', async () => {
  expect(shown()).toBe(false)
  watch.current = tabsAt(-300)
  await scroll()
  expect(shown()).toBe(true)
  expect(frame().hasAttribute('data-bar-shown')).toBe(true)
  watch.current = tabsAt(400)
  await scroll()
  expect(shown()).toBe(false)
  expect(frame().hasAttribute('data-bar-shown')).toBe(false)
})

it('stays as it is while the page is hidden and has no size', async () => {
  watch.current = tabsAt(-300)
  await scroll()
  watch.current = tabsAt(0, 0)
  await scroll()
  expect(shown()).toBe(true)
})
