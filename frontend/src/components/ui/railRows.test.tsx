import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { I18nProvider } from '@lingui/react'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import type { RecommendationItem } from '../../api/hooks'
import { useRowItems } from '../discover/useRowItems'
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

const items = ['1', '2', '3'].map((providerId) => ({ providerId }) as RecommendationItem)
const onItems = vi.fn()
let row: string[] | undefined
function Row({ held, loading = false, skip }: { held?: RecommendationItem[]; loading?: boolean; skip?: ReadonlySet<string> }) {
  row = useRowItems(held, loading, skip, (ids) => onItems(ids))?.map((item) => item.providerId)
  return null
}
const draw = (row: React.ReactNode) => act(async () => root.render(<I18nProvider i18n={i18n}>{row}</I18nProvider>))

it('says what a row holds once it has loaded, before anything is skipped', async () => {
  await draw(<Row loading />)
  await draw(<Row held={items} />)
  await draw(<Row held={items} skip={new Set(['2'])} />)
  expect(row).toEqual(['1', '3'])
  expect(onItems.mock.calls).toEqual([[null], [['1', '2', '3']]])
})

it('keeps a row whole when skipping would leave nothing', async () => {
  await draw(<Row held={items} skip={new Set(['1', '2', '3'])} />)
  expect(row).toEqual(['1', '2', '3'])
})

it('draws the end of a rail after its cards', async () => {
  await draw(<Rail end={<button>More</button>}><div key="a" className="discover-rail-item">A</div></Rail>)
  const rail = host.querySelector('.discover-rail')!
  expect([...rail.children].map((el) => el.textContent)).toEqual(['A', 'More'])
  await draw(<Rail end={false}><div key="a" className="discover-rail-item">A</div></Rail>)
  expect(rail.children).toHaveLength(1)
})
