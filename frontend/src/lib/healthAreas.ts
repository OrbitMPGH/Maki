import type { HealthArea, HealthAreaId, HealthAreaState, HealthAreas, HealthCheck } from '../api/health'
import type { NeedsYouEntry } from '../api/needsYou'
import { isOpenIssue } from './healthHide'

const BY_CATEGORY: Record<string, HealthAreaId> = {
  library: 'library',
  connections: 'connections',
  downloads: 'downloads',
  job: 'jobs',
}

const BY_ID: Record<string, HealthAreaId> = { browser: 'downloads', scheduler: 'jobs', upscaler: 'jobs' }

/** The area a check belongs to, sorted as the server sorts them (`HealthAreaService.AreaOf`). */
export function areaOf(check: Pick<HealthCheck, 'id' | 'category'>): HealthAreaId {
  if (check.id.startsWith('legacy:root:')) return 'storage'
  return BY_ID[check.id] ?? BY_CATEGORY[check.category] ?? 'storage'
}

const listed = (needs: string[], checks: string[]) => JSON.stringify([[...needs].sort(), [...checks].sort()])

/** What the areas were worked out from, to compare with what the page shows. */
export const areasKey = (areas: HealthAreas) => listed(areas.needs, areas.openChecks)

export const pageKey = (needs: NeedsYouEntry[], checks: HealthCheck[]) =>
  listed(
    needs.map((entry) => entry.id),
    checks.filter(isOpenIssue).map((check) => check.id),
  )

export type Verdict = 'needs' | 'unchecked' | 'checking' | 'open' | 'fine'

/**
 * What the page opens on. `open` is for when nothing needs anyone and yet not everything is fine: a check
 * that Needs you leaves out, or files that wait for their folder. `fine` is never said before the first check.
 */
export function verdictOf(areas: HealthAreas, needs: number, checking: boolean): Verdict {
  if (needs > 0) return 'needs'
  if (areas.checkedAt === null) return checking ? 'checking' : 'unchecked'
  return areas.areas.every((area) => area.state === 'fine' || area.state === 'unchecked') ? 'fine' : 'open'
}

const BY_WEIGHT: HealthAreaState[] = ['broken', 'look', 'hold', 'unchecked', 'fine']

export const worstState = (areas: HealthArea[]): HealthAreaState =>
  BY_WEIGHT.find((state) => areas.some((area) => area.state === state)) ?? 'unchecked'

/** The areas with something to look at, the worst first, and those a phone sums up in one line. */
export function splitAreas(areas: readonly HealthArea[]): { trouble: HealthArea[]; rest: HealthArea[] } {
  const quiet = (area: HealthArea) => area.state === 'fine' || area.state === 'unchecked'
  return {
    trouble: areas.filter((area) => !quiet(area)).sort((a, b) => BY_WEIGHT.indexOf(a.state) - BY_WEIGHT.indexOf(b.state)),
    rest: areas.filter(quiet),
  }
}

/** Where a cell leads: what it counts, or the area's checks when its figure doesn't count what is wrong. */
export type AreaPlace = 'group' | 'library' | 'files' | 'repairs' | 'checks' | 'queue' | 'activity' | 'jobs'

export function placeOf({ id, state, figure }: HealthArea): AreaPlace {
  const trouble = state === 'look' || state === 'broken'
  switch (id) {
    case 'library':
      return trouble ? 'group' : 'library'
    case 'files':
      return trouble && figure === 'files' ? 'repairs' : 'files'
    case 'downloads':
      if (figure === 'failed') return 'queue'
      return trouble ? 'checks' : 'activity'
    case 'jobs':
      return trouble && figure !== 'failedJobs' ? 'checks' : 'jobs'
    default:
      return 'checks'
  }
}
