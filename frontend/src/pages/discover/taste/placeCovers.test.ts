import { describe, expect, it } from 'vitest'
import { placeCovers, pointAt } from './placeCovers'

const at = (...measures: number[]) => measures.map((measure) => ({ measure }))
const COVER = 50

describe('placeCovers', () => {
  it('puts covers with room on the line at their own point', () => {
    const placed = placeCovers(at(0.9, 0.1, 0.5), 1050, COVER)
    expect(placed.map((p) => [p.x, p.row])).toEqual([
      [100, 0],
      [500, 0],
      [900, 0],
    ])
  })

  it('uses the second row before it moves one', () => {
    const placed = placeCovers(at(0.5, 0.51), 1050, COVER)
    expect(placed.map((p) => [p.x, p.row])).toEqual([
      [500, 0],
      [510, 1],
    ])
  })

  it('never lets two covers of a row overlap or one leave the line', () => {
    const measures = Array.from({ length: 40 }, (_, i) => (i * 37) % 100).map((n) => n / 100)
    for (const width of [280, 700, 1200]) {
      const placed = placeCovers(at(...measures), width, COVER)
      for (const row of [0, 1]) {
        const xs = placed.filter((p) => p.row === row).map((p) => p.x)
        xs.slice(1).forEach((x, i) => expect(x - xs[i]).toBeGreaterThanOrEqual(COVER))
      }
      for (const { x, items } of placed) {
        expect(x).toBeGreaterThanOrEqual(0)
        expect(x).toBeLessThanOrEqual(width - COVER)
        expect(Math.abs(x - pointAt(items[0].measure, width, COVER))).toBeLessThanOrEqual(COVER * 0.75)
      }
      expect(placed.flatMap((p) => p.items)).toHaveLength(40)
    }
  })

  it('stacks what has no room left', () => {
    const placed = placeCovers(at(0.5, 0.5, 0.5, 0.5, 0.5), 1050, COVER)
    expect(placed.length).toBeLessThan(5)
    expect(placed.reduce((sum, p) => sum + p.items.length, 0)).toBe(5)
  })
})
