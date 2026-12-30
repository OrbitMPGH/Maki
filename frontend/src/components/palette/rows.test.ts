import { describe, expect, it } from 'vitest'
import { moved, type Part, type Row } from './rows'

const part = (id: string): Part => ({ id, label: id, does: 'open', press: { to: '/' } })
const row = (parts = 1) =>
  ({ look: 'line', key: '', section: null, parts: Array.from({ length: parts }, (_, i) => part(String(i))) }) as unknown as Row

describe('moved', () => {
  it('goes round the list', () => {
    const rows = [row(3), row(), row()]
    expect(moved(rows, { row: 0, part: 2 }, { key: 'ArrowDown' })).toEqual({ row: 1, part: 0 })
    expect(moved(rows, { row: 0, part: 0 }, { key: 'ArrowUp' })).toEqual({ row: 2, part: 0 })
    expect(moved(rows, { row: 2, part: 0 }, { key: 'ArrowDown' })).toEqual({ row: 0, part: 0 })
    expect(moved(rows, { row: -1, part: 0 }, { key: 'ArrowDown' })).toEqual({ row: 0, part: 0 })
    expect(moved(rows, { row: -1, part: 0 }, { key: 'ArrowUp' })).toEqual({ row: 2, part: 0 })
    expect(moved([], { row: -1, part: 0 }, { key: 'ArrowDown' })).toBeNull()
  })

  it('goes from button to button with Tab, and lets go past the last one', () => {
    const rows = [row(3)]
    expect(moved(rows, { row: 0, part: 0 }, { key: 'Tab' })).toEqual({ row: 0, part: 1 })
    expect(moved(rows, { row: 0, part: 1 }, { key: 'Tab', shift: true })).toEqual({ row: 0, part: 0 })
    expect(moved(rows, { row: 0, part: 2 }, { key: 'Tab' })).toBeNull()
    expect(moved(rows, { row: 0, part: 0 }, { key: 'Tab', shift: true })).toBeNull()
  })
})
