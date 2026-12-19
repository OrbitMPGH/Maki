import type { MessageDescriptor } from '@lingui/core'
import type { Icon } from '../../lib/icons'
import { isRailKey, railIdOf, type PageSection, type RailKey } from '../../api/hooks'

export interface SectionOptionDef {
  key: string
  label: MessageDescriptor
  description?: MessageDescriptor
  hero?: boolean
  icon?: Icon
  choices?: readonly [MessageDescriptor, MessageDescriptor]
}

export interface SectionDef {
  icon: Icon
  label: MessageDescriptor
  description?: MessageDescriptor
  hero?: boolean
  panels?: readonly { key: string; label: MessageDescriptor }[]
  options?: readonly SectionOptionDef[]
  keepHeadings?: boolean
}

export type SectionRegistry = Record<string, SectionDef>

export interface LayoutConfig {
  canonical: readonly string[]
  heroDefaults: Record<string, boolean>
  panels: Record<string, readonly string[]>
  options: Record<string, Record<string, boolean>>
  railAnchor: string | null
}

function railInsertAt(sections: PageSection[], anchor: string | null): number {
  if (anchor == null) return sections.length
  let lastRail = -1
  sections.forEach((s, i) => { if (isRailKey(s.key)) lastRail = i })
  if (lastRail >= 0) return lastRail + 1
  const at = sections.findIndex((s) => s.key === anchor)
  return at >= 0 ? at : sections.length
}

/** Client-side mirror of PageLayouts.Merge so editing reflects live sections and rails. */
export function reconcileLayout(sections: PageSection[], config: LayoutConfig, railIds: number[]): PageSection[] {
  const seen = new Set<string>()
  const out: PageSection[] = []
  const normalize = (s: PageSection): PageSection => {
    const panels = config.panels[s.key]
    const options = config.options[s.key]
    const curPanels = s.panels ?? []
    return {
      ...s,
      hero: s.key in config.heroDefaults ? (s.hero ?? config.heroDefaults[s.key]) : null,
      options: options ? Object.fromEntries(Object.entries(options).map(([k, fb]) => [k, s.options?.[k] ?? fb])) : null,
      panels: panels
        ? [...curPanels.filter((p) => panels.includes(p.key)), ...panels.filter((k) => !curPanels.some((p) => p.key === k)).map((key) => ({ key, enabled: true }))]
        : null,
    }
  }

  for (const s of sections) {
    if ((config.canonical.includes(s.key) || (isRailKey(s.key) && railIds.includes(railIdOf(s.key)))) && !seen.has(s.key)) {
      seen.add(s.key)
      out.push(normalize(s))
    }
  }
  for (const key of config.canonical) {
    if (!seen.has(key)) {
      seen.add(key)
      out.push(normalize({ key, enabled: true }))
    }
  }
  for (const id of railIds) {
    const key: RailKey = `rail:${id}`
    if (seen.has(key)) continue
    seen.add(key)
    out.splice(railInsertAt(out, config.railAnchor), 0, { key, enabled: true, hero: null, panels: null, options: null })
  }
  return out
}

export function moveSection(sections: PageSection[], from: number, to: number): PageSection[] {
  if (from === to || to < 0 || to >= sections.length) return sections
  const next = [...sections]
  next.splice(to, 0, next.splice(from, 1)[0])
  return next
}

export const sameLayout = (a: PageSection[], b: PageSection[]): boolean => JSON.stringify(a) === JSON.stringify(b)

export const sectionVisible = (section: PageSection): boolean =>
  section.enabled && (section.panels == null || section.panels.some((p) => p.enabled))

export function countChanges(draft: PageSection[], baseline: PageSection[]): number {
  const before = new Map(baseline.map((s, i) => [s.key, { i, json: JSON.stringify(s) }]))
  let edited = 0
  const order: number[] = []
  for (const s of draft) {
    const was = before.get(s.key)
    if (!was) { edited++; continue }
    if (was.json !== JSON.stringify(s)) edited++
    order.push(was.i)
  }
  const tails: number[] = []
  for (const v of order) {
    let lo = 0, hi = tails.length
    while (lo < hi) {
      const mid = (lo + hi) >> 1
      if (tails[mid] < v) lo = mid + 1
      else hi = mid
    }
    tails[lo] = v
  }
  return edited + order.length - tails.length
}
