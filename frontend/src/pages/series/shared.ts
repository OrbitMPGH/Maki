import { retryableLazy } from '../../lib/retryableLazy'
import { notifications } from '../../lib/toast'

export const TABS = ['details', 'chapters', 'files'] as const
export type Tab = (typeof TABS)[number]

// Hover alone leaves keyboard users without the reason a control is switched off.
export const TOOLTIP_EVENTS = { hover: true, focus: true, touch: true }

/** Errors are reported globally (see main.tsx); `info` is for an outcome that is neither a failure nor a win. */
export const notify = {
  ok: (message: string) => notifications.show({ message, color: 'var(--ok)' }),
  info: (message: string) => notifications.show({ message, color: 'var(--info)' }),
  warn: (message: string) => notifications.show({ message, color: 'var(--warn)' }),
  err: (message: string) => notifications.show({ message, color: 'var(--danger)' }),
}

export const LazySeriesFilesSection = retryableLazy(() =>
  import('../../components/SeriesFilesSection').then((m) => ({ default: m.SeriesFilesSection })),
)

const creatorKey = (names: string | null | undefined) =>
  (names ?? '').split(',').map((n) => n.trim().toLowerCase()).filter(Boolean).sort().join('|')

/** Story and art credit the same people, so the Metadata panel shows one row for both. */
export function sameCreators(story: string | null | undefined, art: string | null | undefined) {
  const key = creatorKey(story)
  return key !== '' && key === creatorKey(art)
}
