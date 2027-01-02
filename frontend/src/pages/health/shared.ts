import { msg, plural, t } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { chapterRangeLabel } from '../../api/requests'
import { formatBytes } from '../../format'
import type { FileGroup, SeriesMapFile, UnlinkedCase } from '../../api/health'
import {
  IconAlertTriangle,
  IconCheck,
  IconCopy,
  IconFileImport,
  IconFileOff,
  IconFileUnknown,
  IconLock,
  IconRuler,
  type Icon,
} from '../../lib/icons'

export const tone = (status: string) =>
  status === 'error' || status === 'failed' || status === 'corrupt'
    ? 'danger'
    : ['warning', 'partial', 'open', 'review'].includes(status)
      ? 'warn'
      : ['healthy', 'complete', 'completed', 'resolved', 'ok'].includes(status)
        ? 'ok'
        : ['running', 'applying', 'deleting', 'downloading', 'info'].includes(status)
          ? 'info'
          : 'neutral'

export const color = (status: string) => `var(--${tone(status)})`

/** The wire values HealthMonitor and the scan/operation services send. Anything else shows as sent. */
export const STATUS_LABEL: Record<string, MessageDescriptor> = {
  healthy: msg`Healthy`,
  ok: msg`OK`,
  warning: msg`Warning`,
  error: msg`Error`,
  failed: msg`Failed`,
  corrupt: msg`Corrupt`,
  partial: msg`Partial`,
  open: msg`Open`,
  review: msg`Needs review`,
  resolved: msg`Resolved`,
  ignored: msg`Ignored`,
  acknowledged: msg`Acknowledged`,
  pending: msg`Pending`,
  running: msg`Running`,
  applying: msg`Applying`,
  deleting: msg`Deleting`,
  downloading: msg`Downloading`,
  complete: msg`Complete`,
  completed: msg`Completed`,
  cancelled: msg`Cancelled`,
  unavailable: msg`Unavailable`,
  disabled: msg`Disabled`,
}

export const bytes = (size: number, missing: string) => (size < 0 ? missing : formatBytes(size))

/** Rows per page of every paged list, as HealthController returns them. */
export const PAGE_SIZE = 30

export const RUNNING_STATES = ['pending', 'running', 'applying', 'deleting', 'downloading']

/** Operation states with nothing left to do, which the Repairs list lets you dismiss. */
export const FINISHED_STATES = ['completed', 'cancelled', 'failed']

/** HealthScanService's finding kinds, in the order the filter lists them. */
export const FINDING_LABEL: Record<string, MessageDescriptor> = {
  missing: msg`Missing`,
  empty: msg`Empty`,
  corrupt: msg`Corrupt`,
  noPages: msg`No pages`,
  damagedImage: msg`Damaged image`,
  duplicate: msg`Duplicate`,
  unlinked: msg`Not linked`,
  sizeMismatch: msg`Size mismatch`,
  ambiguousNames: msg`Ambiguous names`,
  unreadable: msg`Unreadable`,
}

export const FINDING_STATES = ['open', 'acknowledged', 'ignored', 'resolved']

/** What one copy of a set of identical archives is for. */
export const COPY_ROLE: Record<'keep' | 'spare' | 'missing', MessageDescriptor> = {
  keep: msg`Keep`,
  spare: msg`Spare`,
  missing: msg`Missing`,
}

export const copyRole = (c: { kept: boolean; missing: boolean }) => (c.kept ? 'keep' : c.missing ? 'missing' : 'spare')

/** "Ch. 77–85" from whatever chapters a file backs, or null when none carries a number. */
export function chapterSpan(chapters: { number?: number }[]) {
  const numbers = chapters.map((c) => c.number).filter((n): n is number => n != null)
  return numbers.length === 0 ? null : chapterRangeLabel(Math.min(...numbers), Math.max(...numbers))
}

export interface DeleteReport {
  deleted: number
  failures: { id: number; relativePath: string; message: string }[]
}

/** Finding kinds a new copy fixes: the archive's own bytes are wrong. Mirrors HealthController.Damage. */
export const DAMAGE = ['corrupt', 'damagedImage', 'empty', 'noPages']

/** What a file of a series' map holds: "Ch. 12", "Vol. 3–4", or undefined when its name says nothing. */
export function fileLabel({ number, numberEnd, volume, volumeEnd }: SeriesMapFile): string | undefined {
  if (number != null) return chapterRangeLabel(number, numberEnd ?? number)
  if (volume == null) return undefined
  const range = volumeEnd == null || volumeEnd === volume ? `${volume}` : `${volume}–${volumeEnd}`
  return t`Vol. ${range}`
}

export const GROUP_ICON: Record<FileGroup, Icon> = {
  fine: IconCheck,
  missing: IconFileOff,
  damaged: IconAlertTriangle,
  duplicate: IconCopy,
  unlinked: IconFileImport,
  unreadable: IconLock,
  sizeMismatch: IconRuler,
  other: IconFileUnknown,
}

/** "8 missing": how many files of a series are in one state. */
export function groupCount(group: FileGroup, count: number): string {
  switch (group) {
    case 'missing':
      return plural(count, { one: '# missing', other: '# missing' })
    case 'damaged':
      return plural(count, { one: '# damaged', other: '# damaged' })
    case 'duplicate':
      return plural(count, { one: '# there twice', other: '# there twice' })
    case 'unlinked':
      return plural(count, { one: '# not linked', other: '# not linked' })
    case 'unreadable':
      return plural(count, { one: '# unreadable', other: '# unreadable' })
    case 'sizeMismatch':
      return plural(count, { one: '# size mismatch', other: '# size mismatches' })
    default:
      return plural(count, { one: '# other', other: '# others' })
  }
}

export const CASE_LABEL: Record<UnlinkedCase, MessageDescriptor> = {
  import: msg`Ready to import`,
  rival: msg`Chapter already has a file`,
  noChapter: msg`Chapter not in the series yet`,
  outside: msg`Not in a series folder`,
  unrecognized: msg`Name not recognised`,
  identical: msg`Identical to another file`,
  moved: msg`New path of a missing file`,
}
