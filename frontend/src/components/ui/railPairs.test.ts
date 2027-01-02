import { expect, it } from 'vitest'
import { pairRows, readAgain, type HeldBySection } from './railPairs'

const rows = (held: HeldBySection) => Object.fromEntries(pairRows(Object.keys(held), held))
const n = (count: number | null) => ({ count })

it('puts a rail of one or two titles on the row of the rail after it', () => {
  expect(rows({ a: n(20), b: n(1), c: n(20), d: n(20) })).toEqual({ b: 'first', c: 'second' })
  expect(rows({ a: n(3), b: n(20) })).toEqual({})
})

it('pairs three short ones as two, and the third with the next', () => {
  expect(rows({ a: n(1), b: n(2), c: n(2), d: n(9) })).toEqual({ a: 'first', b: 'second', c: 'first', d: 'second' })
})

it('leaves the last short rail alone', () => {
  expect(rows({ a: n(20), b: n(1) })).toEqual({})
})

it('passes over a section that holds nothing', () => {
  expect(rows({ a: n(2), gone: n(0), b: n(20) })).toEqual({ a: 'first', gone: 'between', b: 'second' })
})

it('never pairs across a section that is no rail, or one still loading', () => {
  expect(rows({ a: n(1), chart: undefined, b: n(20) })).toEqual({})
  expect(rows({ a: n(1), own: n(null), b: n(20) })).toEqual({})
})

it('keeps a section to the side it is good for', () => {
  expect(rows({ a: n(1), tickets: { count: 1, only: 'first' }, b: n(20) })).toEqual({ tickets: 'first', b: 'second' })
  expect(rows({ seeded: { count: 1, only: 'second' }, b: n(20) })).toEqual({})
})

it('counts an own rail that loaded while the page was up, for the next visit', () => {
  const held: HeldBySection = { own: { count: null, again: () => n(1) }, chart: undefined, b: n(20) }
  expect(readAgain(held)).toEqual({ own: n(1), chart: undefined, b: n(20) })
  expect(readAgain(undefined)).toBeUndefined()
})
