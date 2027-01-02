import type { ProfileTierDto, QualityTierName } from '../../../api/upgrades'

/**
 * A profile's kinds and its cutoff as one list, best first, with a line after the last kind that is good enough.
 * Kept in the stored form, so a profile nobody changed is saved as it was read: a cutoff in the middle of a tie
 * stays that kind, and a kind that isn't allowed keeps its place among the others, which still ranks the files
 * there are.
 */
export interface Ladder {
  tiers: ProfileTierDto[]
  cutoff: QualityTierName
  /** What "Same as above" on `tier` changed last, so switching it off again gives exactly that back. */
  before?: { tier: QualityTierName; ladder: Ladder }
}

export const LINE = 'line'
export type LadderItem = QualityTierName | typeof LINE

const without = <T,>(items: T[], item: T) => items.filter((x) => x !== item)
const insert = <T,>(items: T[], index: number, item: T) => [...items.slice(0, index), item, ...items.slice(index)]

/** Kinds that count the same, highest first. A grouped row joins the one above it. */
export function ties(tiers: ProfileTierDto[]): ProfileTierDto[][] {
  const groups: ProfileTierDto[][] = []
  for (const row of tiers) {
    if (row.grouped && groups.length > 0) groups[groups.length - 1].push(row)
    else groups.push([row])
  }
  return groups
}

const tieOf = (tiers: ProfileTierDto[], tier: QualityTierName) =>
  ties(tiers).find((group) => group.some((row) => row.tier === tier)) ?? []

/** The last allowed kind that is good enough. The line stands under it. */
export function lastGoodEnough({ tiers, cutoff }: Ladder): QualityTierName {
  const groups = ties(tiers)
  const at = groups.findIndex((group) => group.some((row) => row.tier === cutoff))
  const above = groups.slice(0, at + 1).flat().filter((row) => row.allowed)
  return (above.at(-1) ?? tiers.find((row) => row.allowed))?.tier ?? cutoff
}

/** The kinds that may be downloaded with the line among them, as the list shows them. */
export function ladderItems(ladder: Ladder): LadderItem[] {
  const last = lastGoodEnough(ladder)
  return ladder.tiers.filter((row) => row.allowed).flatMap((row) => (row.tier === last ? [row.tier, LINE] : [row.tier]))
}

export const neverDownloaded = ({ tiers }: Ladder): QualityTierName[] =>
  tiers.filter((row) => !row.allowed).map((row) => row.tier)

/** Whether files of this kind that are there already are left alone, allowed or not. */
export function isGoodEnough({ tiers, cutoff }: Ladder, tier: QualityTierName): boolean {
  const groups = ties(tiers)
  const at = (kind: QualityTierName) => groups.findIndex((group) => group.some((row) => row.tier === kind))
  return at(tier) <= at(cutoff)
}

/** The allowed kind above this one, across the line. */
export function kindAbove({ tiers }: Ladder, tier: QualityTierName): QualityTierName | null {
  const allowed = tiers.filter((row) => row.allowed)
  return allowed[allowed.findIndex((row) => row.tier === tier) - 1]?.tier ?? null
}

/** Whether it counts the same as the allowed kind above it. */
export function isTied(ladder: Ladder, tier: QualityTierName): boolean {
  const above = kindAbove(ladder, tier)
  return above !== null && tieOf(ladder.tiers, tier).some((row) => row.tier === above)
}

/** The line goes under `last`, or under its whole tie. The stored cutoff stays while it is one of that tie. */
function withLineUnder(tiers: ProfileTierDto[], last: QualityTierName | undefined, cutoff: QualityTierName): Ladder {
  const allowed = tieOf(tiers, last ?? tiers.find((row) => row.allowed)?.tier ?? cutoff).filter((row) => row.allowed)
  return { tiers, cutoff: allowed.some((row) => row.tier === cutoff) ? cutoff : (allowed.at(-1)?.tier ?? cutoff) }
}

const kindBefore = (items: LadderItem[], index: number) =>
  items.slice(0, index).findLast((item): item is QualityTierName => item !== LINE)

/** Takes a kind out. The next of its tie leads that tie then. */
function lift(tiers: ProfileTierDto[], tier: QualityTierName): ProfileTierDto[] {
  const at = tiers.findIndex((row) => row.tier === tier)
  return tiers.flatMap((row, i) =>
    i === at ? [] : [i === at + 1 && !tiers[at].grouped && row.grouped ? { ...row, grouped: false } : row],
  )
}

/**
 * Puts an item at `index` of the shown list without it. A kind between two that count the same joins them,
 * anywhere else it counts on its own. One that wasn't allowed is allowed then. The line never stands above
 * everything, and never inside a tie.
 */
export function place(ladder: Ladder, item: LadderItem, index: number): Ladder {
  const rest = without(ladderItems(ladder), item)
  if (item === LINE) return withLineUnder(ladder.tiers, kindBefore(rest, index), ladder.cutoff)

  const tiers = lift(ladder.tiers, item)
  const before = rest[index - 1]
  const after = rest[index]
  const above = kindBefore(rest, index)
  const below = rest.slice(index).find((x): x is QualityTierName => x !== LINE)
  const joins =
    before !== undefined && after !== undefined && before !== LINE && after !== LINE &&
    tieOf(tiers, before).some((row) => row.tier === after)
  let at = 0
  if (above) {
    at = tiers.findIndex((row) => row.tier === above) + 1
    // Past what is tied to the kind above but not shown, which would be tied to this one otherwise.
    if (!joins) while (tiers[at]?.grouped) at++
  } else if (below) {
    at = tiers.findIndex((row) => row.tier === tieOf(tiers, below)[0].tier)
  }
  const placed = insert(tiers, at, { tier: item, allowed: true, grouped: joins })
  const shown = insert<LadderItem>(rest, index, item)
  return withLineUnder(placed, kindBefore(shown, shown.indexOf(LINE)), ladder.cutoff)
}

export const sameLadder = (a: Ladder, b: Ladder) =>
  a.cutoff === b.cutoff &&
  a.tiers.every((row, i) => {
    const other = b.tiers[i]
    return row.tier === other.tier && row.allowed === other.allowed && row.grouped === other.grouped
  })

/** One step up or down: the nearest place that changes something. Null when there is none. */
export function step(ladder: Ladder, item: LadderItem, direction: -1 | 1): Ladder | null {
  const items = ladderItems(ladder)
  for (let to = items.indexOf(item) + direction; to >= 0 && to < items.length; to += direction) {
    const next = place(ladder, item, to)
    if (!sameLadder(next, ladder)) return next
  }
  return null
}

/**
 * "Same as above" on or off. Kinds that are never downloaded and stand between the two stay out of the tie:
 * they go above it when their files are good enough, and below it when those can be replaced.
 */
export function tie(ladder: Ladder, tier: QualityTierName, on: boolean): Ladder {
  const above = kindAbove(ladder, tier)
  if (!above || isTied(ladder, tier) === on) return ladder
  if (!on && ladder.before?.tier === tier) return ladder.before.ladder
  const { tiers, cutoff } = ladder
  const to = tiers.findIndex((row) => row.tier === tier)
  if (!on) {
    const apart = tiers.map((row, i) => (i === to ? { ...row, grouped: false } : row))
    return withLineUnder(apart, lastGoodEnough(ladder), cutoff)
  }
  const joined = tieOf(tiers, above)
  const start = tiers.indexOf(joined[0])
  const between = tiers.slice(start + joined.length, to)
  let end = to + 1
  while (tiers[end]?.grouped) end++
  const tied = [
    ...tiers.slice(0, start),
    ...between.filter((row) => isGoodEnough(ladder, row.tier)),
    ...joined,
    { ...tiers[to], grouped: true },
    ...tiers.slice(to + 1, end),
    ...between.filter((row) => !isGoodEnough(ladder, row.tier)),
    ...tiers.slice(end),
  ]
  return { ...withLineUnder(tied, lastGoodEnough(ladder), cutoff), before: { tier, ladder } }
}

/** Moves a kind to "Never download". It keeps its place. Null for the last one allowed. */
export function forbid(ladder: Ladder, tier: QualityTierName): Ladder | null {
  const items = without(ladderItems(ladder), tier)
  if (items.length < 2) return null
  const tiers = ladder.tiers.map((row) => (row.tier === tier ? { ...row, allowed: false } : row))
  return withLineUnder(tiers, kindBefore(items, items.indexOf(LINE)), ladder.cutoff)
}

/** Back to the place it had. */
export const allow = (ladder: Ladder, tier: QualityTierName): Ladder => ({
  tiers: ladder.tiers.map((row) => (row.tier === tier ? { ...row, allowed: true } : row)),
  cutoff: ladder.cutoff,
})
