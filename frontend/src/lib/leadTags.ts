import type { RecommendationItem } from '../api/hooks'

/** What a card leads with, such as "Body Horror". `name` is the catalogue's own spelling. */
export interface Lead {
  kind: 'tag' | 'genre'
  name: string
}

/** What a list has decided so far. Hand it to the next call for the same list. */
export interface LeadMemory {
  /** The titles of the last call, in their order. */
  shown: readonly string[]
  /** Every title decided, those since taken out as well. Null has no tag to lead with. */
  leads: ReadonlyMap<string, Lead | null>
}

type Item = Pick<
  RecommendationItem,
  'providerId' | 'matchedTags' | 'matchedGenres' | 'relationKind' | 'relatedToTitle' | 'becauseOfTitle' | 'authorMatch' | 'coRead' | 'coReadWithTitle'
>

/** More titles gone than this at once and it is another list, not the same one with a title passed on. */
const TAKEN_OUT = 3

/** Themes that are no praise for a title, nor for whoever is told they fit. Word beginnings, as the catalogue spells its tags. */
const DARK = new RegExp(
  String.raw`\b(?:suicid|self-harm|death|dead\b|dying|abus|cannibal|terroris|violen|gore\b|guro|murder|massacre|genocide|execution` +
    String.raw`|tortur|mutilat|dismember|human (?:experiment|sacrifice|traffic)|organ traffic|kidnap|hostage|slave|enslaved|assault` +
    String.raw`|harass|bully|stalker|molest|rape|incest|twincest|lolicon|shotacon|pedophil|necrophil|bestial|prostitut|drug|addict` +
    String.raw`|depression|trauma|illness|disease|cancer\b|miscarriage|abortion|racism|discrimination)`,
  'i',
)
/** Kinds of story that only sound like one of them. */
const NOT_DARK = /\b(?:death game|game of death|murder mystery|comedic violence)\b/i
export const isDark = (tag: string) => DARK.test(tag) && !NOT_DARK.test(tag)

/** A reason that names a series or an author says more than a tag, and keeps the first place. */
export const namesItsReason = (item: Item) =>
  Boolean((item.relationKind && item.relatedToTitle) || item.becauseOfTitle || item.authorMatch || (item.coRead && item.coReadWithTitle))

function sameList(shown: readonly string[], known: ReadonlyMap<string, unknown>, before: readonly string[]): boolean {
  const place = new Map(shown.map((id, index) => [id, index]))
  let last = -1
  let gone = 0
  for (const id of before) {
    const at = place.get(id)
    if (at === undefined) gone++
    else if (at < last) return false
    else last = at
  }
  return gone <= TAKEN_OUT && gone < before.length && shown.some((id) => known.has(id))
}

/**
 * The tag each title of a list leads with: the rarest in the list of those it matched, a genre where it
 * matched none, and never the one its neighbour has. It keeps clear of the card after that as well, so
 * two cards that meet when the one between them goes don't say the same. A dark theme never leads: with no
 * other match the card gives its next reason.
 *
 * With `before` a title keeps its words while the list grows, loses a title or gets it back. A list in a
 * new order, or without most of what it held, starts over.
 */
export function leadTags(items: readonly Item[], before?: LeadMemory): LeadMemory {
  const shown = items.map((item) => item.providerId)
  const leads = new Map(before && sameList(shown, before.leads, before.shown) ? before.leads : [])

  const often = new Map<string, number>()
  for (const { matchedTags } of items) for (const tag of new Set(matchedTags)) often.set(tag, (often.get(tag) ?? 0) + 1)

  const leadAt = (index: number) => leads.get(shown[index])?.name
  items.forEach((item, index) => {
    if (leads.has(item.providerId)) return
    if (namesItsReason(item)) {
      leads.set(item.providerId, null)
      return
    }
    const beside = [leadAt(index - 1), leadAt(index + 1)]
    const near = [leadAt(index - 2), leadAt(index + 2)]
    const pick = (names: readonly string[]) => {
      const free = names.filter((name) => !beside.includes(name))
      return free.find((name) => !near.includes(name)) ?? free.at(0)
    }
    const tag = pick(item.matchedTags.filter((name) => !isDark(name)).sort((a, b) => often.get(a)! - often.get(b)!))
    const genre = tag === undefined ? pick(item.matchedGenres) : undefined
    leads.set(item.providerId, tag !== undefined ? { kind: 'tag', name: tag } : genre !== undefined ? { kind: 'genre', name: genre } : null)
  })
  return { shown, leads }
}
