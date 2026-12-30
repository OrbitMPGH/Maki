import type { SeriesRequest } from '../../api/requests'

/**
 * Where a request stands for the person who asked:
 * - `waiting`: nobody has answered
 * - `later`: kept for later, until `returnsAt`
 * - `approving`: the yes is being carried out
 * - `coming`: said yes to, and not all of it here
 * - `ready`: all of it here
 * - `hidden`: said yes to, in a folder this person can't open
 * - `gone`: said yes to, and since removed from the library
 * - `refused`: said no to
 */
export type RequestStage = 'waiting' | 'later' | 'approving' | 'coming' | 'ready' | 'hidden' | 'gone' | 'refused'

type Tracked = Pick<
  SeriesRequest,
  'status' | 'returnsAt' | 'seriesId' | 'hidden' | 'have' | 'wanted' | 'newer'
>

/** How many chapters the request is for: what came out after the answer was not asked for. */
export const goalOf = (r: Pick<SeriesRequest, 'wanted' | 'newer'>) => Math.max(0, (r.wanted ?? 0) - (r.newer ?? 0))

export function stageOf(r: Tracked, now = Date.now()): RequestStage {
  if (r.status === 'Rejected') return 'refused'
  if (r.status === 'Processing') return 'approving'
  if (r.status === 'Pending') return r.returnsAt && new Date(r.returnsAt).getTime() > now ? 'later' : 'waiting'
  if (r.hidden) return 'hidden'
  if (r.seriesId == null) return 'gone'
  const have = r.have ?? 0
  return have > 0 && have >= goalOf(r) ? 'ready' : 'coming'
}

const UNDER_WAY: ReadonlySet<RequestStage> = new Set(['waiting', 'later', 'approving', 'coming'])

/** What is under way first, then the rest, each newest first. */
export function inOrder(requests: readonly SeriesRequest[], now = Date.now()): SeriesRequest[] {
  const rank = (r: SeriesRequest) => (UNDER_WAY.has(stageOf(r, now)) ? 0 : 1)
  return [...requests].sort((a, b) => rank(a) - rank(b) || b.created.localeCompare(a.created) || b.id - a.id)
}

/** Whether asking again makes sense: the answer was no, or it is gone, and nothing newer is about the same series. */
export function canAskAgain(r: SeriesRequest, all: readonly SeriesRequest[]): boolean {
  const stage = stageOf(r)
  if (stage !== 'refused' && stage !== 'gone') return false
  if (r.kind === 'Chapters' ? r.seriesId == null : r.metadataProviderId == null) return false
  return !all.some(
    (other) =>
      other.id !== r.id &&
      other.kind === r.kind &&
      other.created > r.created &&
      (r.kind === 'Chapters' ? other.seriesId === r.seriesId : other.metadataProviderId === r.metadataProviderId),
  )
}
