import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, expect, it } from 'vitest'
import { i18n } from '../../i18n'
import { SettingsFocusContext, type SettingsFocus } from '../../pages/settings/newSettings'
import { useDrillPages } from '../ui/DrillPanel'
import { SettingRow } from './SettingRow'
import { SettingsRows } from './SettingsRow'
import { SettingsRowsDrill, SettingsRowsDrillPage } from './SettingsRowsDrill'

const PAGES = { limits: 'main', times: 'main' } as const
function Card() {
  const pages = useDrillPages<'main' | 'limits' | 'times'>('main', { main: 'main', ...PAGES })
  return (
    <section className="settings-section">
      <div>
        <SettingsRowsDrill
          page={pages.page}
          depth={pages.depth}
          onTarget={pages.reset}
          targetPages={{ least: 'limits', most: 'limits', wait: 'times' }}
          onTargetPage={pages.open}
        >
          {pages.page === 'main' && (
            <SettingsRows>
              <SettingRow label="Limits" value="" onOpen={() => pages.open('limits')} />
              <SettingRow label="Times" value="" onOpen={() => pages.open('times')} />
            </SettingsRows>
          )}
          {pages.page === 'limits' && (
            <SettingsRowsDrillPage title="Limits page" backRef={pages.backRef} onBack={pages.back}>
              <input aria-label="Least" />
            </SettingsRowsDrillPage>
          )}
          {pages.page === 'times' && (
            <SettingsRowsDrillPage title="Times page" backRef={pages.backRef} onBack={pages.back}>
              <input aria-label="Wait" />
            </SettingsRowsDrillPage>
          )}
        </SettingsRowsDrill>
      </div>
    </section>
  )
}

let host: HTMLElement
let root: Root
const rows = () => [...host.querySelectorAll('.setting-row-label')].map((el) => el.textContent)
const show = (ids: string[] | null, why: SettingsFocus['why'] = 'find') =>
  act(async () =>
    root.render(
      <MantineProvider env="test">
        <I18nProvider i18n={i18n}>
          <MemoryRouter>
            <input aria-label="Search" />
            <div className="new-setting-focus">
              <SettingsFocusContext value={{ why, ids: ids && new Set(ids) }}>
                <Card />
              </SettingsFocusContext>
            </div>
          </MemoryRouter>
        </I18nProvider>
      </MantineProvider>,
    ),
  )

beforeEach(() => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
})

it('opens the page that has all the settings looked for, without moving it or taking the focus', async () => {
  await show(['least', 'most'])
  expect(host.textContent).toContain('Limits page')
  expect(host.querySelectorAll('[data-drill-pane]')).toHaveLength(1)

  const search = host.querySelector<HTMLInputElement>('[aria-label="Search"]')!
  search.focus()
  await show(['wait'])
  expect(host.textContent).toContain('Times page')
  expect(host.textContent).not.toContain('Limits page')
  expect(document.activeElement).toBe(search)

  // On two pages: back at the rows that lead to them.
  await show(['least', 'wait'])
  expect(rows()).toEqual(['Limits', 'Times'])
})

it('shows its rows whole when the settings are behind them, also on the New tab', async () => {
  await show(['least'], 'new')
  expect(rows()).toEqual(['Limits', 'Times'])
  expect(host.querySelector('.settings-drill')!.hasAttribute('data-new-control')).toBe(true)
})

it('stays on the page the reader went to', async () => {
  await show(['least'])
  await act(async () => host.querySelector<HTMLElement>('.drill-back')!.click())
  await show(['least'])
  expect(host.querySelector('.setting-row')).not.toBeNull()
})
