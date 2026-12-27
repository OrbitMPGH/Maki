import type { HealthCheck, HideRequest } from '../api/health'
import type { NeedsYouEntry } from '../api/needsYou'

/** Statuses that mean somebody has to look at this. Everything else is passing or informational. */
const ISSUE = ['error', 'warning', 'unavailable']

export const isIssue = (check: HealthCheck) => ISSUE.includes(check.status)

/** What the header's badge counts: a problem nobody hid. */
export const isOpenIssue = (check: HealthCheck) => isIssue(check) && !check.acknowledged

/** The checks behind a row of Needs you. None for file problems and repairs, which have states of their own. */
export function checkIdsOf(entry: NeedsYouEntry): string[] {
  const ids = entry.facts.checkIds
  return Array.isArray(ids) ? ids.filter((id): id is string => typeof id === 'string') : []
}

/**
 * The checks as the page lists them under the Needs you group: open problems the group doesn't have,
 * then what is hidden, then the rest. A check that was just hidden is under Hidden at once, although the
 * group may still name it until its own answer arrives.
 */
export function splitChecks(checks: HealthCheck[], entries: NeedsYouEntry[]) {
  const inGroup = new Set(entries.flatMap(checkIdsOf))
  return {
    open: checks.filter((c) => isOpenIssue(c) && !inGroup.has(c.id)),
    hidden: checks.filter((c) => isIssue(c) && c.acknowledged),
    passing: checks.filter((c) => !isIssue(c)),
  }
}

/** The calls that put checks back to how they are now, hidden or not, one per way they were hidden. */
export function hideStateOf(ids: string[], checks: HealthCheck[]): HideRequest[] {
  const byId = new Map(checks.map((c) => [c.id, c]))
  const calls = new Map<string, HideRequest>()
  for (const id of ids) {
    const check = byId.get(id)
    const how = check?.acknowledged ? (check.hiddenFor ?? 'worse') : null
    const until = how === 'week' ? (check?.hiddenUntil ?? undefined) : undefined
    const key = `${how}|${until ?? ''}`
    const call = calls.get(key)
    if (call) call.ids.push(id)
    else calls.set(key, { ids: [id], for: how, until })
  }
  return [...calls.values()]
}
