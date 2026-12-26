import { act, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { i18n } from '../../i18n'
import { ConfirmDialog, type ConfirmItem } from './ConfirmDialog'

let host: HTMLElement
let root: Root

const show = (node: ReactNode) =>
  act(async () => {
    root.render(
      <MantineProvider env="test">
        <I18nProvider i18n={i18n}>{node}</I18nProvider>
      </MantineProvider>,
    )
  })

const dialog = (props: Partial<Parameters<typeof ConfirmDialog>[0]> = {}) => (
  <ConfirmDialog opened onClose={() => {}} onConfirm={() => {}} title="Remove MangaDex?" confirmLabel="Remove source" {...props} />
)

const chapters = (count: number | 'counting' | undefined): ConfirmItem => ({
  effect: 'goes',
  count,
  label: (n) => (n === undefined ? 'Chapters only MangaDex lists' : `${n} chapters only MangaDex lists`),
})
const files = (value: 'keep' | 'delete', onChange = () => {}): ConfirmItem => ({
  effect: 'choice',
  label: '8 files become unlinked',
  choice: { value, onChange },
})

const lines = () => [...document.querySelectorAll('.confirm-item')]
const button = (name: string) => [...document.querySelectorAll('button')].find((b) => b.textContent === name)

beforeEach(() => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  // `env="test"` renders the modal in place instead of in a portal, so the host has to be on the page.
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
})
afterEach(() => {
  act(() => root.unmount())
  host.remove()
})

describe('ConfirmDialog', () => {
  it('says each effect in words as well as in colour', async () => {
    await show(dialog({ items: [chapters(12), { effect: 'stays', label: 'The rest' }, files('keep'), { effect: 'note', label: 'By the way' }] }))
    expect(lines().map((l) => l.querySelector('.confirm-item-label')?.textContent)).toEqual([
      'Goes 12 chapters only MangaDex lists',
      'Stays The rest',
      'Your choice 8 files become unlinked',
      'By the way',
    ])
    expect(new Set(lines().map((l) => l.querySelector('svg')?.innerHTML)).size).toBe(4)
  })

  it('holds the place of a number on its way and reads without one', async () => {
    await show(dialog({ items: [chapters('counting')] }))
    expect(lines()[0].getAttribute('aria-busy')).toBe('true')
    expect(document.querySelector('.confirm-item-counting')).not.toBeNull()
    await show(dialog({ items: [chapters(undefined)] }))
    expect(lines()[0].hasAttribute('aria-busy')).toBe(false)
    expect(document.querySelector('.confirm-item-counting')).toBeNull()
    expect(lines()[0].textContent).toBe('Goes Chapters only MangaDex lists')
    await show(dialog({ items: [chapters(0)] }))
    expect(lines()[0].textContent).toBe('Goes 0 chapters only MangaDex lists')
  })

  it('turns a choice into a loss once it is on Delete', async () => {
    const onChange = vi.fn()
    await show(dialog({ items: [files('keep', onChange)] }))
    expect(lines()[0].getAttribute('data-effect')).toBe('choice')
    const group = document.querySelector('[role="radiogroup"]')!
    expect(document.getElementById(group.getAttribute('aria-labelledby')!)?.textContent).toBe('8 files become unlinked')
    await act(async () => document.querySelector<HTMLInputElement>('input[value="delete"]')!.click())
    expect(onChange).toHaveBeenCalledWith('delete')
    await show(dialog({ items: [files('delete', onChange)] }))
    expect(lines()[0].getAttribute('data-effect')).toBe('goes')
    expect(lines()[0].textContent).toContain('Goes 8 files become unlinked')
  })

  it('holds the other actions while one is running', async () => {
    const alternative = { label: 'Only unlink', onClick: () => {} }
    await show(dialog({ alternative, loading: true, items: [files('keep')] }))
    expect(button('Only unlink')?.disabled).toBe(true)
    expect(document.querySelector<HTMLInputElement>('input[value="delete"]')?.disabled).toBe(true)
    await show(dialog({ alternative: { ...alternative, loading: true } }))
    expect(button('Remove source')?.disabled).toBe(true)
    await show(dialog({ alternative }))
    expect(button('Remove source')?.disabled).toBe(false)
  })

  it('shows the context above the description, and the media in place of the tile', async () => {
    await show(dialog({ media: <img alt="" />, context: 'From Glass Harbor', description: 'Two sources stay.' }))
    expect(document.querySelector('.modal-heading-description')?.textContent).toBe('From Glass HarborTwo sources stay.')
    expect(document.querySelector('.confirm-tile')).toBeNull()
    await show(dialog())
    expect(document.querySelector('.confirm-tile')).not.toBeNull()
    expect(document.querySelector('.confirm-items')).toBeNull()
  })
})
