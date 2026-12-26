import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { i18n } from '../../i18n'
import { FigureStrip, type Figure } from './FigureStrip'

const host = document.createElement('div')
const root = createRoot(host)

function show(figures: Figure[], loading?: boolean) {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  act(() =>
    root.render(
      <MantineProvider>
        <I18nProvider i18n={i18n}>
          <MemoryRouter>
            <FigureStrip figures={figures} loading={loading} />
          </MemoryRouter>
        </I18nProvider>
      </MantineProvider>,
    ),
  )
  return [...host.querySelectorAll<HTMLElement>('.figure-strip-item')]
}

const missing = { label: 'Missing', value: 599, action: 'Show series' }

describe('FigureStrip', () => {
  afterEach(() => act(() => root.render(null)))

  it('adds nothing to a strip without targets or shares', () => {
    const [cell] = show([{ label: 'Series', value: 1489 }])
    expect(host.querySelector('.figure-strip')!.outerHTML).toBe(
      '<div class="figure-strip" style="--figures: 1;"><div class="figure-strip-item">' +
        '<span class="figure-strip-n">1,489</span><span class="figure-strip-l">Series</span></div></div>',
    )
    expect(cell.tagName).toBe('DIV')
  })

  it('makes a real link of `to` and a button of `onPress`', () => {
    const onPress = vi.fn()
    const [link, button] = show([
      { ...missing, to: '/library' },
      { ...missing, label: 'Monitored', onPress },
    ])
    expect(link.tagName).toBe('A')
    expect(link.getAttribute('href')).toBe('/library')
    expect(button.tagName).toBe('BUTTON')
    // Not a filter, so it must not be announced as a toggle.
    expect(button.hasAttribute('aria-pressed')).toBe(false)
    act(() => button.click())
    expect(onPress).toHaveBeenCalledOnce()
  })

  it('says whether a filter is on', () => {
    const [off, on] = show([
      { ...missing, onPress: () => {}, active: false },
      { ...missing, label: 'Monitored', onPress: () => {}, active: true },
    ])
    expect(off.getAttribute('aria-pressed')).toBe('false')
    expect(off.hasAttribute('data-active')).toBe(false)
    expect(on.getAttribute('aria-pressed')).toBe('true')
    expect(on.hasAttribute('data-active')).toBe(true)
  })

  it('leaves a zero plain, unless its filter is on', () => {
    const [zero, dash, active] = show([
      { ...missing, value: 0, onPress: () => {} },
      { ...missing, label: 'Pace', value: '-', zero: true, onPress: () => {} },
      { ...missing, label: 'Monitored', value: 0, onPress: () => {}, active: true },
    ])
    expect(zero.tagName).toBe('DIV')
    expect(dash.tagName).toBe('DIV')
    expect(active.tagName).toBe('BUTTON')
  })

  it('is plain while loading, with the bar kept but empty', () => {
    const [cell] = show([{ ...missing, to: '/library', share: { value: 0, total: 0 } }], true)
    expect(cell.tagName).toBe('DIV')
    expect(cell.querySelector<HTMLElement>('.figure-strip-share .progress-bar-fill')!.style.width).toBe('0%')
  })

  it.each([
    [2, 1000, '0.2%'],
    [599, 599, '100%'],
    [700, 599, '100%'],
  ])('draws %i of %i as %s', (value, total, width) => {
    show([{ ...missing, share: { value, total } }])
    expect(host.querySelector<HTMLElement>('.figure-strip-share .progress-bar-fill')!.style.width).toBe(width)
  })

  it('draws nothing for a share of zero or of nothing', () => {
    show([
      { ...missing, share: { value: 0, total: 599 } },
      { ...missing, label: 'Monitored', share: { value: 3, total: 0 } },
    ])
    const fills = [...host.querySelectorAll<HTMLElement>('.figure-strip-share .progress-bar-fill')]
    expect(fills.map((fill) => fill.style.width)).toEqual(['0%', '0%'])
  })

  it('moves the tip from the label to the whole cell', () => {
    const [cell] = show([{ ...missing, onPress: () => {}, tip: 'Chapters without a file.' }])
    expect(cell.querySelector('[tabindex]')).toBeNull()
    expect(cell.querySelector(`[id="${cell.getAttribute('aria-describedby')}"]`)?.textContent).toBe(
      'Chapters without a file.',
    )
  })
})

// Both targets at once is a mistake the types refuse.
// @ts-expect-error `to` and `onPress` exclude each other
export const both: Figure = { label: 'Missing', value: 1, to: '/library', onPress: () => {} }
