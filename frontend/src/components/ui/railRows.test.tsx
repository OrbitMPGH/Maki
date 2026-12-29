import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { I18nProvider } from '@lingui/react'
import { afterEach, beforeEach, expect, it } from 'vitest'
import { Rail } from './Rail'

const host = document.createElement('div')
let root = createRoot(host)
beforeEach(() => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  document.body.append(host)
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
})

const draw = (row: React.ReactNode) => act(async () => root.render(<I18nProvider i18n={i18n}>{row}</I18nProvider>))

it('draws the end of a rail after its cards', async () => {
  await draw(<Rail end={<button>More</button>}><div key="a" className="discover-rail-item">A</div></Rail>)
  const rail = host.querySelector('.discover-rail')!
  expect([...rail.children].map((el) => el.textContent)).toEqual(['A', 'More'])
  await draw(<Rail end={false}><div key="a" className="discover-rail-item">A</div></Rail>)
  expect(rail.children).toHaveLength(1)
})
