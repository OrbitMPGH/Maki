import { act, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { afterEach, beforeEach, expect, it } from 'vitest'
import { userEvent } from 'vitest/browser'
import { i18n } from '../../i18n'
import { UnsavedSettingsContext, useReportUnsaved } from './SaveButton'
import { SettingsRow } from './SettingsRow'

let host: HTMLElement
let root: Root
const unsaved = new Set<string>()
const report = (id: string, dirty: boolean) => void (dirty ? unsaved.add(id) : unsaved.delete(id))

function Editor({ saved, onCancel }: { saved: string; onCancel: () => void }) {
  const [name, setName] = useState(saved)
  useReportUnsaved(name !== saved)
  return (
    <>
      <input aria-label="Name" value={name} onChange={(e) => setName(e.currentTarget.value)} />
      <button onClick={onCancel}>Cancel</button>
    </>
  )
}

function Profile() {
  const [open, setOpen] = useState(false)
  return (
    <SettingsRow title="Night" opened={open} onToggle={() => setOpen((value) => !value)} lazy>
      <Editor saved="Night" onCancel={() => setOpen(false)} />
    </SettingsRow>
  )
}

const header = () => host.querySelector<HTMLButtonElement>('.settings-row-head')!
const field = () => host.querySelector<HTMLInputElement>('input')
const press = (el: HTMLElement) => act(async () => el.click())
const type = (text: string) => act(async () => userEvent.fill(field()!, text))

beforeEach(async () => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  unsaved.clear()
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
  await act(async () =>
    root.render(
      <MantineProvider env="test">
        <I18nProvider i18n={i18n}>
          <UnsavedSettingsContext value={report}>
            <Profile />
          </UnsavedSettingsContext>
        </I18nProvider>
      </MantineProvider>,
    ),
  )
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
})

it('keeps what was typed when its header closes it, and says so', async () => {
  await press(header())
  await type('Late night')
  await press(header())
  expect(header().getAttribute('aria-expanded')).toBe('false')
  expect(header().textContent).toContain('Not saved')
  expect(unsaved.size).toBe(1)

  await press(header())
  expect(field()!.value).toBe('Late night')
  expect(header().textContent).not.toContain('Not saved')
})

it('starts from the saved values after Cancel, also when it was closed with something typed before', async () => {
  await press(header())
  await type('Late night')
  await press(header())
  await press(header())
  await press(host.querySelectorAll('button')[1])
  await act(async () => new Promise((resolve) => setTimeout(resolve, 600)))
  expect(field()).toBeNull()
  expect(unsaved.size).toBe(0)

  await press(header())
  expect(field()!.value).toBe('Night')
})

it('takes its body down when it closes with nothing typed', async () => {
  await press(header())
  await press(header())
  await act(async () => new Promise((resolve) => setTimeout(resolve, 600)))
  expect(field()).toBeNull()
})
