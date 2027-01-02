import { describe, expect, it } from 'vitest'
import { groupSpreads, pairRuns, shiftedStart, turnsFrom, wideFromSizes } from '../pages/reader/useSpreads'

type Size = readonly [number, number] | null
const PAGE: Size = [800, 1200]
const SPREAD: Size = [1600, 1200]
// Three pages stitched into one.
const BANNER: Size = [2880, 1200]

const pages = (count: number) => Array.from({ length: count }, () => PAGE)
/** The groups from 1, as the page counter names them. */
function group(sizes: Size[], starts: number[] = [], window?: [number, number]) {
  const runs = pairRuns(sizes.length, wideFromSizes(sizes), sizes, starts)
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

  it('keeps the first pairs when only some sizes were known and a page between turns out wide', () => {
    const sizes: Size[] = [...pages(3), null, ...pages(2), SPREAD, ...pages(2)]
    const known = wideFromSizes(sizes)
    const first = (wide: Record<number, boolean>) => groupSpreads(9, pairRuns(9, wide, sizes))[0]
    expect(first(known)).toEqual([0, 1])
    expect(first({ ...known, 3: true })).toEqual([0, 1])
  })

  it('starts a pair where the reader asked, in that run only', () => {
    const sizes = [...pages(4), SPREAD, ...pages(4)]
    expect(group(sizes, [1])).toEqual(['1', '2-3', '4', '5', '6-7', '8-9'])
    expect(group(sizes, [6])).toEqual(['1-2', '3-4', '5', '6', '7-8', '9'])
    expect(group(pages(6), [4])).toEqual(['1-2', '3-4', '5-6'])
  })

  it('shifts every kind of run by one from any page in it', () => {
    for (const length of [2, 3, 6, 7]) {
      const [run] = pairRuns(length, {}, null)
      for (let page = 0; page < length; page++) {
        const start = shiftedStart(run, page)
        expect(start >= 0 && start < length).toBe(true)
        expect(pairRuns(length, {}, null, [start])[0]).toMatchObject({ offset: !run.offset, shifted: true })
      }
    }
  })

  it('keeps a shift right when the sizes arrive on a later visit', () => {
    const sizes = [...pages(6), SPREAD, ...pages(3)]
    const [cold] = pairRuns(10, {}, null)
    const start = shiftedStart(cold, 1)
    const [warm] = pairRuns(10, wideFromSizes(sizes), sizes, [start])
    expect(warm).toMatchObject({ offset: false, shifted: false })
  })

  it('keeps the shifted pair on screen when an earlier page turns out wide', () => {
    const [run] = pairRuns(8, {}, null)
    const start = shiftedStart(run, 5)
    const shown = (wide: Record<number, boolean>) =>
      groupSpreads(8, pairRuns(8, wide, null, [start])).find((spread) => spread.includes(5))
    expect(shown({})).toEqual([4, 5])
    expect(shown({ 2: true })).toEqual([4, 5])
  })

  it('keeps the pairing when credit pages are left out', () => {
    expect(group([...pages(6), SPREAD], [], [1, 6])).toEqual(['2', '3-4', '5-6', '7'])
  })

  it('shows every page alone outside double page', () => {
    expect(groupSpreads(3, null)).toEqual([[0], [1], [2]])
  })
})

describe('what a turn brings up', () => {
  const single = [[0], [1], [2]]
  const name = ({ back, forward }: ReturnType<typeof turnsFrom>) =>
    [back, forward].map((turn) => turn && `${turn.spread.join('-')}:${turn.half}`)

  it('is the spread before and the one after, and nothing past the ends', () => {
    const pairs = [[0], [1, 2], [3]]
    expect(pairs.map((_, i) => name(turnsFrom(pairs, i, null)))).toEqual([[null, '1-2:0'], ['0:0', '3:0'], ['1-2:0', null]])
    expect(name(turnsFrom([], 0, null))).toEqual([null, null])
  })

  it('is the other half of a wide page shown in halves', () => {
    const wide = { 1: true }
    expect(name(turnsFrom(single, 0, { half: 0, wide }))).toEqual([null, '1:0'])
    expect(name(turnsFrom(single, 1, { half: 0, wide }))).toEqual(['0:0', '1:1'])
    expect(name(turnsFrom(single, 1, { half: 1, wide }))).toEqual(['1:0', '2:0'])
    // Going back lands on the half read last.
    expect(name(turnsFrom(single, 2, { half: 0, wide }))).toEqual(['1:1', null])
  })
})
