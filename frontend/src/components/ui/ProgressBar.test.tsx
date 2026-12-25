import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterAll, describe, expect, it } from 'vitest'
import { ProgressBar } from './ProgressBar'
import { progressLength } from './progressLength'

describe('progressLength', () => {
  it('is the number over its total', () => {
    expect(progressLength(43)).toBe(43)
    expect(progressLength(59, 72)).toBeCloseTo(81.94, 2)
  })

  it('has no minimum: zero is empty and a sliver stays a sliver', () => {
    expect(progressLength(0, 72)).toBe(0)
    expect(progressLength(1, 1000)).toBe(0.1)
  })

  it('never passes the track, and an unknown total is empty', () => {
    expect(progressLength(80, 72)).toBe(100)
    expect(progressLength(5, 0)).toBe(0)
    expect(progressLength(-3, 10)).toBe(0)
  })
})

describe('ProgressBar', () => {
  const host = document.createElement('div')
  const root = createRoot(host)
  const show = async (bar: React.ReactElement) => {
    await act(async () => root.render(bar))
    return host.firstElementChild as HTMLElement
  }
  const width = (bar: HTMLElement, part: 'fill' | 'rest') =>
    bar.querySelector<HTMLElement>(`.progress-bar-${part}`)?.style.width

  afterAll(() => act(() => root.unmount()))

  it('puts the second stretch after the first and keeps both on the track', async () => {
    const bar = await show(<ProgressBar kind="disk" value={50} max={80} rest={20} />)
    expect([width(bar, 'fill'), width(bar, 'rest')]).toEqual(['62.5%', '25%'])
    const over = await show(<ProgressBar kind="disk" value={70} max={80} rest={20} />)
    expect([width(over, 'fill'), width(over, 'rest')]).toEqual(['87.5%', '12.5%'])
    const none = await show(<ProgressBar kind="disk" value={80} max={80} rest={0} />)
    expect(width(none, 'rest')).toBeUndefined()
  })

  it('is hidden without a name, and carries its value with one', async () => {
    const plain = await show(<ProgressBar kind="share" value={43} />)
    expect(plain.getAttribute('aria-hidden')).toBe('true')
    expect(plain.getAttribute('role')).toBeNull()
    const named = await show(<ProgressBar kind="read" value={12} max={40} label="Reading progress" />)
    expect(named.getAttribute('aria-hidden')).toBeNull()
    expect(named.getAttribute('role')).toBe('progressbar')
    expect(named.getAttribute('aria-valuenow')).toBe('12')
    expect(named.getAttribute('aria-valuemax')).toBe('40')
  })

  it('claims no value while nothing is counted', async () => {
    const bar = await show(<ProgressBar kind="working" value={null} label="Scanning" />)
    expect(bar.hasAttribute('data-indeterminate')).toBe(true)
    expect(bar.hasAttribute('aria-valuenow')).toBe(false)
  })
})
