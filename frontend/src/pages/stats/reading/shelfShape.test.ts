import { describe, expect, it } from 'vitest'
import { shelfShape } from './shelfShape'

describe('shelfShape', () => {
  it.each([1, 2, 3, 4, 5, 6, 7, 8, 9])('leaves no hole with %i covers', (count) => {
    const { columns, cells } = shelfShape(count)
    expect(cells).toHaveLength(count)
    // A big cover takes four cells of two rows.
    expect(cells.reduce((sum, cell) => sum + (cell.big ? 4 : 1), 0)).toBe(columns * 2)
    // A phone's rows are six wide, and a big cover there takes four of them twice.
    const sixths = cells.reduce((sum, { phone }) => sum + { big: 8, half: 3, third: 2 }[phone], 0)
    if (count > 1) expect(sixths % 6).toBe(0)
  })

  it('makes the first cover the large one', () => {
    expect(shelfShape(9).columns).toBe(6)
    expect(shelfShape(9).cells.map((cell) => cell.big)).toEqual([true, ...Array(8).fill(false)])
    expect(shelfShape(9).cells[0].phone).toBe('big')
  })

  it('has nothing for nothing', () => {
    expect(shelfShape(0)).toEqual({ columns: 0, cells: [] })
  })
})
