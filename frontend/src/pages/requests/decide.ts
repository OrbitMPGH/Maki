import type { RequestReasons, SeriesRequest } from '../../api/requests'

export type RequestTab = 'decide' | 'way' | 'done'

/** Kept for later, and its month isn't over. */
export const isKept = (r: SeriesRequest, now: number) =>
  r.status === 'Pending' && r.returnsAt !== null && Date.parse(r.returnsAt) > now

/** Which of the page's tabs a request stands in. */
export function tabOf(r: SeriesRequest, now: number): RequestTab {
  if (r.status === 'Processing') return 'decide'
  if (r.status === 'Pending') return isKept(r, now) ? 'done' : 'decide'
  if (r.status === 'Rejected' || r.seriesId === null) return 'done'
  const have = r.have ?? 0
  const wanted = r.wanted ?? 0
  // Chapters nobody wanted before are in the queue without counting as wanted. A new series has none at
  // all until a source lists them.
  const coming = have < wanted || (r.waiting ?? 0) > 0 || (r.kind === 'NewSeries' && wanted === 0)
  return coming ? 'way' : 'done'
}

const at = (date: string | null) => (date === null ? 0 : Date.parse(date))

/** To decide: what most people ask for first, then the newest. One that came back is as new as its return. */
export function byAsked(a: SeriesRequest, b: SeriesRequest): number {
  const when = (r: SeriesRequest) => Math.max(at(r.created), at(r.returnsAt))
  return b.people.length - a.people.length || when(b) - when(a) || b.id - a.id
}

/** The other tabs: what comes back first, then the latest answer. */
export function byAnswered(a: SeriesRequest, b: SeriesRequest): number {
  const kept = Number(b.status === 'Pending') - Number(a.status === 'Pending')
  if (kept !== 0) return kept
  if (a.status === 'Pending') return at(a.returnsAt) - at(b.returnsAt)
  return at(b.resolvedAt) - at(a.resolvedAt) || b.id - a.id
}

/** What was answered on this visit. Its card is one line, in its place, until the tab or the page changes. */
export interface Answer {
  /** As it was when it was answered, so the line keeps the card's place. */
  request: SeriesRequest
  kind: 'yes' | 'no' | 'later' | 'taken'
  /** What the server made of it. Null for one another admin answered or deleted. */
  result: SeriesRequest | null
  /** A yes that found the series in the library, so nothing was added. */
  there?: boolean
}

/** The cards and lines of To decide, in order. `held` is waiting for the server and stays a card until then. */
export function decideList(
  requests: SeriesRequest[],
  answers: ReadonlyMap<number, Answer>,
  held: ReadonlySet<number>,
  now: number,
): SeriesRequest[] {
  const open = requests.filter((r) => !answers.has(r.id) && (held.has(r.id) || tabOf(r, now) === 'decide'))
  return [...open, ...[...answers.values()].map((answer) => answer.request)].sort(byAsked)
}

export type ReasonKey = keyof RequestReasons

/** What a yes does, for the button that says so. */
export type YesKind = { kind: 'add' } | { kind: 'addAndDownload' } | { kind: 'download'; count: number | null } | { kind: 'approve' }

export function yesKind(
  request: SeriesRequest,
  /** Chapters a yes would queue, for a series in the library. Undefined until it is known. */
  missing: number | undefined,
  /** Whether any source is switched on that a new series could download from. */
  hasSource: boolean,
): YesKind {
  if (needsFolder(request)) {
    return hasSource && request.chapterCount !== 0 ? { kind: 'addAndDownload' } : { kind: 'add' }
  }
  return missing === 0 ? { kind: 'approve' } : { kind: 'download', count: missing ?? null }
}

/** A series that isn't in the library yet needs a place. */
export const needsFolder = (r: SeriesRequest) => r.kind === 'NewSeries' && r.seriesId === null
