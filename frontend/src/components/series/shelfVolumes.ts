import type { ChapterProgressDto } from '../../api/reader'
import type { ChapterDto } from '../../api/types'
import type { VolumeStripKind } from './ChapterTableRows'
import { groupByVolume, readStateOf, type VolumeGroup, type VolumeQueueState } from './chapterTable'

/** What the one line under a volume says. `count` is how many chapters it speaks for. */
export type VolumeState =
  | { kind: 'failed' | 'fileMissing' | 'queued' | 'missing' | 'onDisk' | 'removed'; count: number }
  | { kind: 'next'; chapter: ChapterDto }
  | { kind: 'read' }
  | { kind: 'notWanted' }

export interface VolumeOnShelf extends VolumeGroup {
  ids: number[]
  strip: VolumeStripKind[]
  state: VolumeState
  /** The chapter you read next is in it. */
  next: boolean
  /** Everything it has on disk is read, and nothing of it is still to come. */
  read: boolean
  onDisk: boolean
  /** What its open book reads: the next chapter, else its first unread one, else its first. */
  open: ChapterDto | null
  /** Wanted, not here and not on the way. */
  missing: number[]
  wanted: number
  from: number | null
  to: number | null
}

export interface ShelfOf {
  chapters: readonly ChapterDto[]
  descending: boolean
  progress: ReadonlyMap<number, ChapterProgressDto>
  queue: ReadonlyMap<number, VolumeQueueState>
  /** Off, and nothing on the shelf speaks of reading. */
  readTracking: boolean
  nextChapterId: number | null | undefined
}

/** The volumes in their order, with what each card says. Chapters that name no volume come last, as one. */
export function volumesOnShelf({ chapters, descending, ...rest }: ShelfOf): VolumeOnShelf[] {
  return groupByVolume(chapters, descending).map((group) => describe(group, rest))
}

function describe(
  group: VolumeGroup,
  { progress, queue, readTracking, nextChapterId }: Omit<ShelfOf, 'chapters' | 'descending'>,
): VolumeOnShelf {
  // Volume by volume it runs forward, whatever the order of the shelf.
  const inOrder = [...group.chapters].sort((a, b) => (a.number ?? Infinity) - (b.number ?? Infinity))
  const strip: VolumeStripKind[] = []
  const missing: number[] = []
  const count = { failed: 0, fileMissing: 0, queued: 0, onDisk: 0, read: 0, removed: 0, absent: 0, wanted: 0 }
  let first: ChapterDto | null = null
  let unread: ChapterDto | null = null
  let next: ChapterDto | null = null

  for (const chapter of inOrder) {
    const here = chapter.hasFile && !chapter.fileMissing
    const state = readStateOf(progress.get(chapter.id))
    const read = readTracking && (state.read || state.watched)
    const queued = queue.get(chapter.id)
    if (chapter.wanted) count.wanted++
    if (here) {
      count.onDisk++
      first ??= chapter
      if (read) count.read++
      else unread ??= chapter
      if (chapter.id === nextChapterId) next = chapter
    }

    if (queued === 'failed') {
      count.failed++
      strip.push('failed')
    } else if (queued === 'active') {
      count.queued++
      strip.push('active')
    } else if (chapter.hasFile && chapter.fileMissing) {
      count.fileMissing++
      strip.push('missing')
    } else if (readTracking && state.watched) strip.push('watched')
    else if (chapter.hasFile) strip.push(read ? 'read' : 'downloaded')
    else if (!chapter.wanted) strip.push('unwanted')
    else if (chapter.fileRemovedAt) {
      count.removed++
      strip.push('removed')
    } else {
      count.absent++
      strip.push('none')
      // As on the volume's heading in the list: one waiting for its release is no gap to fill.
      if (queued === undefined) missing.push(chapter.id)
    }
  }

  const toCome = count.absent + count.queued + count.failed + count.fileMissing
  const read = count.onDisk > 0 && count.read === count.onDisk && toCome === 0
  const state: VolumeState = next
    ? { kind: 'next', chapter: next }
    : count.failed > 0
      ? { kind: 'failed', count: count.failed }
      : count.fileMissing > 0
        ? { kind: 'fileMissing', count: count.fileMissing }
        : count.queued > 0
          ? { kind: 'queued', count: count.queued }
          : count.absent > 0
            ? { kind: 'missing', count: count.absent }
            : read
              ? { kind: 'read' }
              : count.onDisk > 0
                ? { kind: 'onDisk', count: count.onDisk }
                : count.removed > 0
                  ? { kind: 'removed', count: count.removed }
                  : { kind: 'notWanted' }
  const numbers = inOrder.flatMap((c) => (c.number === null ? [] : [c.number]))
  return {
    ...group,
    ids: group.chapters.map((c) => c.id),
    strip,
    state,
    next: next !== null,
    read,
    onDisk: count.onDisk > 0,
    open: next ?? unread ?? first,
    missing,
    wanted: count.wanted,
    from: numbers[0] ?? null,
    to: numbers.at(-1) ?? null,
  }
}
