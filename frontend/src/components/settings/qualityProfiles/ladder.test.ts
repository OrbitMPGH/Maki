import { describe, expect, it } from 'vitest'
import type { QualityTierName } from '../../../api/upgrades'
import {
  allow,
  forbid,
  isGoodEnough,
  isTied,
  ladderItems,
  LINE,
  neverDownloaded,
  place,
  sameLadder,
  step,
  tie,
  type Ladder,
} from './ladder'

const KINDS: Record<string, QualityTierName> = { V: 'volume', O: 'official', S: 'scanlator', A: 'aggregator', U: 'unknown' }

/** "V O~ S! A U" with a cutoff: `~` counts the same as the one above, `!` isn't allowed. */
const ladder = (text: string, cutoff: string): Ladder => ({
  tiers: text.split(' ').map((word) => ({ tier: KINDS[word[0]], allowed: !word.includes('!'), grouped: word.includes('~') })),
  cutoff: KINDS[cutoff],
})
const letter = (tier: string) => tier[0].toUpperCase()
const stored = (l: Ladder) =>
  `${l.tiers.map((r) => `${letter(r.tier)}${r.grouped ? '~' : ''}${r.allowed ? '' : '!'}`).join(' ')} at ${letter(l.cutoff)}`
/** The list as it is drawn: `|` is the line, `~` a kind tied to the one above it. */
const drawn = (l: Ladder) =>
  ladderItems(l).map((item) => (item === LINE ? '|' : `${letter(item)}${isTied(l, item) ? '~' : ''}`)).join(' ')

describe('what a stored profile looks like', () => {
  it('draws the line under the cutoff', () => {
    expect(drawn(ladder('V O S A U', 'O'))).toBe('V O | S A U')
    expect(drawn(ladder('V O S A U', 'U'))).toBe('V O S A U |')
  })

  it('draws the line under the whole tie the cutoff is in, and keeps the stored cutoff', () => {
    const any = ladder('V O S~ A~ U~', 'O')
    expect(drawn(any)).toBe('V O S~ A~ U~ |')
    expect(any.cutoff).toBe('official')
  })

  it('takes a kind that is not allowed out of the list and still knows how it ranks', () => {
    const l = ladder('V! O S! A U', 'O')
    expect(drawn(l)).toBe('O | A U')
    expect(neverDownloaded(l)).toEqual(['volume', 'scanlator'])
    expect(isGoodEnough(l, 'volume')).toBe(true)
    expect(isGoodEnough(l, 'scanlator')).toBe(false)
  })

  it('sees a tie across a kind that is not allowed', () => {
    expect(drawn(ladder('V O!~ S~ A U', 'V'))).toBe('V S~ | A U')
  })
})

describe('moving', () => {
  it('steps over the line before it steps over the next kind', () => {
    const one = step(ladder('V O S A U', 'O'), 'scanlator', -1)!
    expect(stored(one)).toBe('V O S A U at S')
    expect(stored(step(one, 'scanlator', -1)!)).toBe('V S O A U at O')
  })

  it('moves the line over a tie at once', () => {
    const l = ladder('V O S~ A U', 'V')
    const down = step(l, LINE, 1)!
    expect(drawn(down)).toBe('V O S~ | A U')
    expect(drawn(step(down, LINE, -1)!)).toBe('V | O S~ A U')
  })

  it('never puts the line above everything', () => {
    expect(step(ladder('V O S A U', 'V'), LINE, -1)).toBeNull()
    expect(drawn(step(ladder('V O S A U', 'V'), 'volume', 1)!)).toBe('O | V S A U')
    expect(drawn(place(ladder('V O S A U', 'O'), LINE, 0))).toBe('V | O S A U')
  })

  it('leaves a tie at its end and joins one in its middle', () => {
    const l = ladder('V O S~ A~ U~', 'O')
    const top = place(l, 'unknown', 1)
    expect(drawn(top)).toBe('V U O S~ A~ |')
    expect(drawn(place(top, 'unknown', 2))).toBe('V O U~ S~ A~ |')
    expect(drawn(place(l, 'official', 5))).toBe('V S A~ U~ | O')
  })

  it('stops at both ends', () => {
    expect(step(ladder('V O S A U', 'O'), 'volume', -1)).toBeNull()
    expect(step(ladder('V O S A U', 'O'), 'unknown', 1)).toBeNull()
  })

  it('keeps a kind that is not allowed with the one it is tied to', () => {
    expect(stored(place(ladder('V O S!~ A U', 'O'), 'aggregator', 2))).toBe('V O S~! A U at A')
    expect(stored(place(ladder('V O S! A U', 'O'), 'unknown', 0))).toBe('U V O S! A at O')
  })
})

describe('counting the same', () => {
  it('takes the line along when a kind under it is tied to one above', () => {
    const l = tie(ladder('V O S A U', 'O'), 'scanlator', true)
    expect(stored(l)).toBe('V O S~ A U at O')
    expect(drawn(l)).toBe('V O S~ | A U')
  })

  it('leaves a kind that is never downloaded out of the tie', () => {
    const below = tie(ladder('V O! S A~ U', 'V'), 'scanlator', true)
    expect(stored(below)).toBe('V S~ A~ O! U at V')
    expect(isGoodEnough(below, 'official')).toBe(false)
    const above = tie(ladder('V O! S A U', 'S'), 'scanlator', true)
    expect(stored(above)).toBe('O! V S~ A U at S')
    expect(isGoodEnough(above, 'official')).toBe(true)
  })

  it('gives back the order and the line when it is switched off again', () => {
    for (const [text, cutoff] of [['V O! S A U', 'V'], ['V O! S A U', 'S'], ['V O!~ S A U', 'V'], ['V O S A U', 'O']]) {
      const start = ladder(text, cutoff)
      expect(stored(tie(tie(start, 'scanlator', true), 'scanlator', false))).toBe(stored(start))
    }
  })

  it('keeps the line where it is when the last of a tie counts on its own again', () => {
    const l = tie(ladder('V O S~ A U', 'O'), 'scanlator', false)
    expect(drawn(l)).toBe('V O S | A U')
    expect(l.cutoff).toBe('scanlator')
  })
})

describe('never downloading', () => {
  it('keeps the place of the kind, and gives it back', () => {
    const start = ladder('V O S A U', 'S')
    const off = forbid(start, 'official')!
    expect(stored(off)).toBe('V O! S A U at S')
    expect(stored(allow(off, 'official'))).toBe(stored(start))
  })

  it('moves the line up when the cutoff itself is no longer allowed', () => {
    expect(stored(forbid(ladder('V O S A U', 'O'), 'official')!)).toBe('V O! S A U at V')
    expect(stored(forbid(ladder('V O S A U', 'V'), 'volume')!)).toBe('V! O S A U at O')
  })

  it('refuses the last one', () => {
    expect(forbid(ladder('V! O S! A! U!', 'O'), 'official')).toBeNull()
  })

  it('takes a dropped kind where it was dropped', () => {
    expect(stored(place(ladder('V! O S A U', 'O'), 'volume', 2))).toBe('O V S A U at O')
  })
})

it('always leaves a profile the server takes, whatever is moved where', () => {
  const kinds = Object.values(KINDS)
  const seen = new Set<string>()
  const queue = [ladder('V O S A U', 'O'), ladder('V O S~ A~ U~', 'O'), ladder('V! O S~ A! U~', 'S')]
  while (queue.length > 0) {
    const l = queue.pop()!
    const key = stored(l)
    if (seen.has(key)) continue
    seen.add(key)
    expect(l.tiers.map((row) => row.tier).sort()).toEqual([...kinds].sort())
    expect(l.tiers[0].grouped).toBe(false)
    expect(l.tiers.find((row) => row.tier === l.cutoff)?.allowed).toBe(true)
    const items = ladderItems(l)
    expect(items.filter((item) => item === LINE)).toHaveLength(1)
    expect(items[0]).not.toBe(LINE)
    if (seen.size > 4000) continue
    for (const item of items) for (let to = 0; to < items.length; to++) queue.push(place(l, item, to))
    for (const kind of kinds) {
      if (!items.includes(kind)) {
        queue.push(allow(l, kind))
        for (let to = 0; to <= items.length; to++) queue.push(place(l, kind, to))
        continue
      }
      queue.push(tie(l, kind, !isTied(l, kind)))
      const off = forbid(l, kind)
      if (off) queue.push(off)
    }
  }
  expect(seen.size).toBeGreaterThan(1000)
})

it('puts a kind that counts on its own, and the line, back where it was dropped from', () => {
  for (const l of [ladder('V O S A U', 'O'), ladder('V O S~ A~ U~', 'O'), ladder('V O S~ A U', 'S')]) {
    const items = ladderItems(l)
    const alone = (item: (typeof items)[number], after = items[items.indexOf(item) + 1]) =>
      item === LINE || !(isTied(l, item) || (after && after !== LINE && isTied(l, after)))
    items.forEach((item, index) => {
      if (alone(item)) expect(sameLadder(place(l, item, index), l)).toBe(true)
    })
  }
})
