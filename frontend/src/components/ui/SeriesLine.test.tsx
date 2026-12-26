import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { MantineProvider } from '@mantine/core'
import { MemoryRouter, useLocation } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { SeriesLine } from './SeriesLine'

const host = document.createElement('div')
const root = createRoot(host)

function Path() {
  return <output>{useLocation().pathname}</output>
}

function show(line: React.ReactNode) {
  act(() =>
    root.render(
      <MantineProvider>
        <MemoryRouter initialEntries={['/activity']}>
          {line}
          <Path />
        </MemoryRouter>
      </MantineProvider>,
    ),
  )
}

const path = () => host.querySelector('output')!.textContent
const press = (el: Element, init?: MouseEventInit, type = 'click') =>
  act(() => void el.dispatchEvent(new MouseEvent(type, { bubbles: true, cancelable: true, button: 0, ...init })))

describe('SeriesLine', () => {
  beforeEach(() => document.body.append(host))
  afterEach(() => {
    act(() => root.render(null))
    host.remove()
  })

  it('has one link, named by the title', () => {
    show(
      <SeriesLine seriesId={4} title="Lanterns" coverUrl="/c.jpg" meta={['Ch. 3']} pills={<b>New</b>} end="3h ago" />,
    )
    const links = host.querySelectorAll('a, button')
    expect(links).toHaveLength(1)
    expect(links[0].textContent).toBe('Lanterns')
    expect(links[0].getAttribute('href')).toBe('/series/4')
    expect(host.querySelector('.thumb')!.getAttribute('data-series-cover')).toBe('4')
    press(links[0])
    expect(path()).toBe('/series/4')
  })

  it('does not open the series when a button in it is pressed', () => {
    const onPress = vi.fn()
    show(<SeriesLine seriesId={4} title="Lanterns" coverUrl={null} end={<button onClick={onPress}>Retry</button>} />)
    const button = host.querySelector('button')!
    expect(button.closest('a')).toBeNull()
    press(button)
    expect(onPress).toHaveBeenCalledOnce()
    expect(path()).toBe('/activity')
  })

  it('is plain text without a series, and while it is told not to be a link', () => {
    show(<SeriesLine seriesId={null} title="Lanterns" coverUrl={null} />)
    expect(host.querySelector('a, button')).toBeNull()
    show(<SeriesLine seriesId={4} link={false} title="Lanterns" coverUrl={null} />)
    expect(host.querySelector('a, button')).toBeNull()
  })

  it('leads elsewhere and still marks the cover with its series', () => {
    show(<SeriesLine seriesId={4} to="/read/9" title="Lanterns" coverUrl="/c.jpg" />)
    expect(host.querySelector('a')!.getAttribute('href')).toBe('/read/9')
    expect(host.querySelector('.thumb')!.getAttribute('data-series-cover')).toBe('4')
  })

  it('tells a follow in this tab from one in another', () => {
    const onFollow = vi.fn()
    show(<SeriesLine seriesId={4} title="Lanterns" onFollow={onFollow} />)
    const link = host.querySelector('a')!
    link.addEventListener('click', (e) => e.ctrlKey && e.preventDefault())
    press(link, { ctrlKey: true })
    press(link, { button: 1 }, 'auxclick')
    press(link)
    expect(onFollow.mock.calls).toEqual([[true], [true], [false]])
  })

  it('draws no cover when none is given, and the brand tile for null', () => {
    show(<SeriesLine title="Lanterns" />)
    expect(host.querySelector('.thumb')).toBeNull()
    show(<SeriesLine title="Lanterns" coverUrl={null} />)
    expect(host.querySelector('.thumb')!.hasAttribute('data-empty')).toBe(true)
  })

  it('leaves out facts that are empty', () => {
    show(<SeriesLine title="Lanterns" meta={[null, false, '']} />)
    expect(host.querySelector('.series-line-facts')).toBeNull()
    show(<SeriesLine title="Lanterns" meta={[null, 2019, 'Ch. 3']} />)
    expect(host.querySelectorAll('.series-line-meta .meta-list > span')).toHaveLength(2)
  })
})
