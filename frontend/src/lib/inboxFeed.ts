import { useState } from 'react'
import { INBOX_CATEGORIES, type InboxEventType, type InboxItem } from '../api/inbox'

/** Small news of one kind, drawn as one line. Its rows and every count stay what they were. */
export interface InboxFold {
  kind: string
  /** Newest first, at least three, all of one day. */
  items: InboxItem[]
}

const FOLD_FROM = 3

export const isFold = (entry: InboxItem | InboxFold): entry is InboxFold => 'items' in entry

/** The reader's own calendar day. */
export function inboxDay(createdAt: string): string {
  const date = new Date(createdAt)
  if (Number.isNaN(date.getTime())) return 'unknown'
  return `${date.getFullYear()}-${date.getMonth()}-${date.getDate()}`
}

/** The end of the run of one kind and one day that starts at `from`. */
function runEnd(items: InboxItem[], from: number): number {
  const { kind, createdAt } = items[from]
  let to = from + 1
  if (!kind) return to
  const day = inboxDay(createdAt)
  while (to < items.length && items[to].kind === kind && inboxDay(items[to].createdAt) === day) to++
  return to
}

/** Folds each run of three or more rows of one kind on one day. */
export function foldInbox(items: InboxItem[]): (InboxItem | InboxFold)[] {
  const entries: (InboxItem | InboxFold)[] = []
  for (let from = 0; from < items.length; ) {
    const to = runEnd(items, from)
    const run = items.slice(from, to)
    if (run.length >= FOLD_FROM) entries.push({ kind: items[from].kind!, items: run })
    else entries.push(...run)
    from = to
  }
  return entries
}

/** Rows at the end that stand on their own only because the rest of their run isn't loaded yet. */
export function looseTail(items: InboxItem[]): InboxItem[] {
  for (let from = 0; from < items.length; ) {
    const to = runEnd(items, from)
    if (to === items.length) return items[from].kind && to - from < FOLD_FROM ? items.slice(from) : []
    from = to
  }
  return []
}

/**
 * Which folds are open, kept by the rows in them: a fold that grows with the next page, or loses a row,
 * is still the one that was opened.
 */
export function useOpenFolds() {
  const [opened, setOpened] = useState<ReadonlySet<number>>(new Set())
  const isOpen = (fold: InboxFold) => fold.items.some((item) => opened.has(item.id))
  const keepOpen = (items: InboxItem[]) => {
    if (items.length > 0) setOpened((now) => new Set([...now, ...items.map((item) => item.id)]))
  }
  const toggle = (fold: InboxFold) => {
    if (!isOpen(fold)) return keepOpen(fold.items)
    const closed = new Set(fold.items.map((item) => item.id))
    setOpened((now) => new Set([...now].filter((id) => !closed.has(id))))
  }
  return { isOpen, toggle, keepOpen }
}

/** The one Read that is filled: the first chapter from the top that is still unread. */
export const firstToRead = (items: InboxItem[]): number | null =>
  items.find((item) => item.readChapterId != null && !item.read)?.id ?? null

/** The bell's filters. */
export type BellView = 'to-read' | 'library' | 'server'

export const BELL_VIEWS: readonly BellView[] = ['to-read', 'library', 'server']

const typesOf = (id: string) => new Set<InboxEventType>(INBOX_CATEGORIES.find((c) => c.id === id)?.types ?? [])
const SYSTEM = typesOf('system')
const REQUESTS = typesOf('requests')

/** Null is a row that only stands under All. `decides`: this person answers requests. */
export function bellViewOf(item: InboxItem, decides: boolean): BellView | null {
  if (item.readChapterId != null) return 'to-read'
  if (SYSTEM.has(item.type) || (decides && REQUESTS.has(item.type))) return 'server'
  return item.seriesId != null ? 'library' : null
}

/** What `?show=` on the notifications page takes for each of the bell's filters. */
export const PAGE_VIEW: Record<BellView, string> = { 'to-read': 'to-read', library: 'library', server: 'system' }
