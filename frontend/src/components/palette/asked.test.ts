import { describe, expect, it } from 'vitest'
import { parseAsked, type Vocabulary } from './asked'

const words: Vocabulary = {
  read: ['lis', 'read', 'open'],
  mark: ['mark read', 'mark read to', 'mark', 'read', 'read to', 'read up to'],
  rate: ['rate', 'score'],
  check: ['check', 'refresh'],
  chapter: ['chapter', 'ch', 'chap'],
  volume: ['volume', 'vol', 'v'],
}
const parse = (typed: string) => parseAsked(typed, words)
const asked = (verb: string | null, name: string, number: number | null = null, volume: number | null = null) => ({
  verb, name, number, volume,
})

describe('parseAsked', () => {
  it.each([
    ['kubo 54', asked(null, 'kubo', 54)],
    ['Kubo  Ch. 54', asked(null, 'kubo', 54)],
    ['kubo ch54', asked(null, 'kubo', 54)],
    ['kubo #54', asked(null, 'kubo', 54)],
    ['kubo 10.5', asked(null, 'kubo', 10.5)],
    ['kubo 10,5', asked(null, 'kubo', 10.5)],
    ['kubo vol 3 ch 2', asked(null, 'kubo', 2, 3)],
    ['read kubo 54', asked('read', 'kubo', 54)],
    ['lis kubo 54', asked('read', 'kubo', 54)],
    ['read kubo', asked('read', 'kubo')],
    ['kubo read 54', asked('mark', 'kubo', 54)],
    ['kubo read up to 54', asked('mark', 'kubo', 54)],
    ['mark kubo read to 54', asked('mark', 'kubo', 54)],
    ['mark read to 54', asked('mark', '', 54)],
    ['read 54', asked('read', '', 54)],
    ['54', asked(null, '', 54)],
    ['rate akira', asked('rate', 'akira')],
    ['akira rate', asked('rate', 'akira')],
    ['check akira', asked('check', 'akira')],
    ['mob psycho 100', asked(null, 'mob psycho', 100)],
  ])('%s', (typed, expected) => expect(parse(typed)).toEqual(expected))

  it.each(['', 'kubo', 'mp100', 'kubo vol 3', 'rate', 'mark kubo read'])('%s asks for nothing', (typed) =>
    expect(parse(typed)).toBeNull(),
  )
})
