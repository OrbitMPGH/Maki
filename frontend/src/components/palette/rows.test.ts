import { describe, expect, it } from 'vitest'
import { moved, type Part, type Row } from './rows'

const part = (id: string): Part => ({ id, label: id, does: 'open', press: { to: '/' } })
const row = (look: 'cover' | 'line', parts = 1) =>
  ({ look, key: '', section: null, parts: Array.from({ length: parts }, (_, i) => part(String(i))) }) as unknown as Row
const covers = [row('cover'), row('cover'), row('cover'), row('line'), row('line')]

describe('moved', () => {
  it('goes round the list', () => {
    const rows = [row('line', 3), row('line'), row('line')]
    expect(moved(rows, { row: 0, part: 2 }, { key: 'ArrowDown' })).toEqual({ row: 1, part: 0 })
    expect(moved(rows, { row: 0, part: 0 }, { key: 'ArrowUp' })).toEqual({ row: 2, part: 0 })
    expect(moved(rows, { row: 2, part: 0 }, { key: 'ArrowDown' })).toEqual({ row: 0, part: 0 })
    expect(moved(rows, { row: -1, part: 0 }, { key: 'ArrowDown' })).toEqual({ row: 0, part: 0 })
    expect(moved(rows, { row: -1, part: 0 }, { key: 'ArrowUp' })).toEqual({ row: 2, part: 0 })
    expect(moved([], { row: -1, part: 0 }, { key: 'ArrowDown' })).toBeNull()
  })

  it('goes from button to button with Tab, and lets go past the last one', () => {
    const rows = [row('line', 3)]
    expect(moved(rows, { row: 0, part: 0 }, { key: 'Tab' })).toEqual({ row: 0, part: 1 })
    expect(moved(rows, { row: 0, part: 1 }, { key: 'Tab', shift: true })).toEqual({ row: 0, part: 0 })
    expect(moved(rows, { row: 0, part: 2 }, { key: 'Tab' })).toBeNull()
    expect(moved(rows, { row: 0, part: 0 }, { key: 'Tab', shift: true })).toBeNull()
  })

  it('takes the covers as one line', () => {
    expect(moved(covers, { row: 1, part: 0 }, { key: 'ArrowDown' })).toEqual({ row: 3, part: 0 })
    expect(moved(covers, { row: 1, part: 0 }, { key: 'ArrowUp' })).toEqual({ row: 4, part: 0 })
    expect(moved(covers, { row: 3, part: 0 }, { key: 'ArrowUp' })).toEqual({ row: 0, part: 0 })
    expect(moved(covers, { row: 4, part: 0 }, { key: 'ArrowDown' })).toEqual({ row: 0, part: 0 })
  })

  it('goes through the covers sideways, and leaves Left and Right to the text otherwise', () => {
    expect(moved(covers, { row: 0, part: 0 }, { key: 'ArrowRight' }, { empty: true })).toEqual({ row: 1, part: 0 })
    expect(moved(covers, { row: 0, part: 0 }, { key: 'ArrowLeft' }, { empty: true })).toEqual({ row: 0, part: 0 })
    expect(moved(covers, { row: 0, part: 0 }, { key: 'ArrowLeft' }, { empty: true, rtl: true })).toEqual({ row: 1, part: 0 })
    expect(moved(covers, { row: 0, part: 0 }, { key: 'ArrowRight' })).toBeNull()
    expect(moved(covers, { row: 3, part: 0 }, { key: 'ArrowRight' }, { empty: true })).toBeNull()
  })
})
