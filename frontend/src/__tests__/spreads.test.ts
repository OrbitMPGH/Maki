import { describe, expect, it } from 'vitest'
import { groupSpreads, pairRuns, wideFromSizes } from '../pages/reader/useSpreads'

type Size = readonly [number, number] | null
const PAGE: Size = [800, 1200]
const SPREAD: Size = [1600, 1200]
// Three pages stitched into one.
const BANNER: Size = [2880, 1200]

const pages = (count: number) => Array.from({ length: count }, () => PAGE)
/** The groups from 1, as the page counter names them. */
function group(sizes: Size[], shifted: number[] = [], window?: [number, number]) {
  const runs = pairRuns(sizes.length, wideFromSizes(sizes), sizes, new Set(shifted))
  return groupSpreads(sizes.length, runs, ...(window ?? [])).map((spread) => spread.map((i) => i + 1).join('-'))
}

describe('double page pairing', () => {
  it('keeps the first page alone when no spread says otherwise', () => {
    expect(group(pages(6))).toEqual(['1', '2-3', '4-5', '6'])
  })

  it('pairs up to the first spread from page 1 when that comes out even', () => {
    expect(group([...pages(6), SPREAD, ...pages(4)])).toEqual(['1-2', '3-4', '5-6', '7', '8-9', '10-11'])
  })

  it('keeps the first page alone when the pages before the spread are odd', () => {
    expect(group([...pages(5), SPREAD, ...pages(2)])).toEqual(['1', '2-3', '4-5', '6', '7-8'])
  })

  it('leaves the odd page over at the end between two spreads', () => {
    expect(group([...pages(2), SPREAD, ...pages(3), SPREAD])).toEqual(['1-2', '3', '4-5', '6', '7'])
  })

  it('leaves a title page behind a wide cover alone', () => {
    expect(group([SPREAD, ...pages(3), SPREAD])).toEqual(['1', '2', '3-4', '5'])
    expect(group([SPREAD, ...pages(4)])).toEqual(['1', '2-3', '4-5'])
  })

  it('takes nothing from a landscape page that is not two pages wide', () => {
    expect(group([...pages(4), BANNER])).toEqual(['1', '2-3', '4', '5'])
  })

  it('does not move the first pairs for a wide page only known from its image', () => {
    const runs = pairRuns(5, { 4: true }, null)
    expect(groupSpreads(5, runs)).toEqual([[0], [1, 2], [3], [4]])
  })

  it('shifts only the run it was asked for', () => {
    const sizes = [...pages(4), SPREAD, ...pages(4)]
    expect(group(sizes, [0])).toEqual(['1', '2-3', '4', '5', '6-7', '8-9'])
    expect(group(sizes, [5])).toEqual(['1-2', '3-4', '5', '6', '7-8', '9'])
    expect(group(pages(6), [0])).toEqual(['1-2', '3-4', '5-6'])
  })

  it('keeps the pairing when credit pages are left out', () => {
    expect(group([...pages(6), SPREAD], [], [1, 6])).toEqual(['2', '3-4', '5-6', '7'])
  })

  it('shows every page alone outside double page', () => {
    expect(groupSpreads(3, null)).toEqual([[0], [1], [2]])
  })
})
