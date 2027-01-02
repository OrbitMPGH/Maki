import type { SeriesMap, SeriesMapFile } from '../api/health'

/** A file as it read when it was picked. */
export interface HealthPick {
  /** What a bulk delete tells the server was reviewed. Never refreshed on a pick that is there. */
  version: string
  relativePath: string
  spare: boolean
  /**
   * Picked as one copy of a duplicate, together with the copy that is kept. Only the spare ones of these
   * may ever be deleted, whatever filter is on by then.
   */
  fromDuplicates: boolean
  /** Open finding kinds, so the bar offers only what applies to the selection. */
  kinds: string[]
  /** It has a finding somebody acknowledged or ignored, which Reopen brings back. */
  reviewed: boolean
  /** The series it was picked under. A file no record points at has none in the list of files. */
  seriesId?: number
}

export interface HealthFileRef {
  id: number
  version: string
  relativePath: string
}

/** Most files one call of `deletions/bulk` takes. */
export const DELETE_CALL_MAX = 100

/** A file of a series' map as a pick. A copy that is kept is never deleted by a pick, as under the Duplicate filter. */
export const mapPick = (file: SeriesMapFile, seriesId: number): [number, HealthPick] => [
  file.id,
  {
    version: file.version,
    relativePath: file.relativePath,
    spare: file.spare,
    fromDuplicates: file.kinds.includes('duplicate'),
    kinds: file.kinds,
    reviewed: file.reviewed,
    seriesId,
  },
]

/** Of the files a filter lists in a series, whether all, some or none are picked. */
export function pickedOf(selected: ReadonlyMap<number, HealthPick>, map: Pick<SeriesMap, 'files'>): 'all' | 'some' | 'none' {
  const listed = map.files.filter((file) => file.listed)
  const picked = listed.filter((file) => selected.has(file.id)).length
  return picked === 0 ? 'none' : picked === listed.length ? 'all' : 'some'
}

/** How many files are picked in each series. */
export function picksBySeries(selected: ReadonlyMap<number, HealthPick>): Map<number, number> {
  const counts = new Map<number, number>()
  for (const { seriesId } of selected.values()) {
    if (seriesId !== undefined) counts.set(seriesId, (counts.get(seriesId) ?? 0) + 1)
  }
  return counts
}

/** Adds picks without touching one that is there: it keeps the version and the sense it was picked in. */
export function addPicks(selected: ReadonlyMap<number, HealthPick>, entries: Iterable<[number, HealthPick]>) {
  const next = new Map(selected)
  for (const [id, pick] of entries) if (!next.has(id)) next.set(id, pick)
  return next
}

/** Takes out what an action handled. What it was not given, or was picked while it ran, stays. */
export function withoutPicks(selected: ReadonlyMap<number, HealthPick>, handled: Iterable<number>) {
  const next = new Map(selected)
  for (const id of handled) next.delete(id)
  return next
}

export const isDeletable = (pick: HealthPick) => !pick.fromDuplicates || pick.spare

export interface DeletePlan {
  /** Files picked by themselves. Their chapters lose them. */
  files: HealthFileRef[]
  /** Spare copies picked under Duplicate. */
  spares: HealthFileRef[]
  /** Copies picked with a duplicate that stay on disk. */
  kept: number[]
  /** How many of `files` and `spares` are already gone from disk, so only their record goes. */
  gone: number
}

export function planDelete(selected: ReadonlyMap<number, HealthPick>): DeletePlan {
  const plan: DeletePlan = { files: [], spares: [], kept: [], gone: 0 }
  for (const [id, pick] of selected) {
    if (!isDeletable(pick)) {
      plan.kept.push(id)
      continue
    }
    ;(pick.fromDuplicates ? plan.spares : plan.files).push({ id, version: pick.version, relativePath: pick.relativePath })
    if (pick.kinds.includes('missing')) plan.gone++
  }
  return plan
}

/** What a delete is done with: all it was given, the copies it kept too, except what it left undone. */
export const settledBy = ({ files, spares, kept }: DeletePlan, remaining: ReadonlySet<number>) =>
  [...files.map((f) => f.id), ...spares.map((f) => f.id), ...kept].filter((id) => !remaining.has(id))

export interface DeleteCall {
  files: HealthFileRef[]
  spares: boolean
}

/**
 * The calls a delete is sent as, in order. The spares go last: a spare and the kept copy of the same bytes
 * can both be picked, and with the kept copy gone first the server refuses the spare instead of taking
 * the last copy.
 */
export function deleteCalls({ files, spares }: Pick<DeletePlan, 'files' | 'spares'>): DeleteCall[] {
  const calls: DeleteCall[] = []
  for (const [refs, flag] of [[files, false], [spares, true]] as const) {
    for (let at = 0; at < refs.length; at += DELETE_CALL_MAX) {
      calls.push({ files: refs.slice(at, at + DELETE_CALL_MAX), spares: flag })
    }
  }
  return calls
}

export interface DeleteFailure {
  id: number
  relativePath: string
  message: string
}

export interface DeleteOutcome {
  deleted: number
  failures: DeleteFailure[]
  /** Still picked afterwards: what was refused, and what a call that failed as a whole left undone. */
  remaining: Set<number>
  /** Why a call failed as a whole. The ones after it were not sent. */
  error?: unknown
}

/** Sends the calls one after another and adds up what happened. */
export async function runDeletes(
  calls: DeleteCall[],
  send: (call: DeleteCall) => Promise<{ deleted?: number; failures?: DeleteFailure[] }>,
): Promise<DeleteOutcome> {
  const outcome: DeleteOutcome = { deleted: 0, failures: [], remaining: new Set() }
  for (let i = 0; i < calls.length; i++) {
    try {
      const result = await send(calls[i])
      outcome.deleted += result.deleted ?? 0
      for (const failure of result.failures ?? []) {
        outcome.failures.push(failure)
        outcome.remaining.add(failure.id)
      }
    } catch (error) {
      outcome.error = error
      for (const call of calls.slice(i)) for (const file of call.files) outcome.remaining.add(file.id)
      break
    }
  }
  return outcome
}
