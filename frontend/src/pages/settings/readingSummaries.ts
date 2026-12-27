import { plural, t } from '@lingui/core/macro'
import type { ProgressSettings, RatingPromptsSettings, ReadingStatusSettings } from '../../api/hooks'
import type { KavitaLiveStatus } from '../../api/reader'
import { formatBytes, formatList } from '../../format'
import type { OfflineChapter } from '../../pwa/contract'

/** What the closed rows of Reading say. They read the active language, so call them while rendering. */

export function shortcutsSummary(changed: number) {
  return changed === 0 ? t`Every key is the default` : plural(changed, { one: '# changed', other: '# changed' })
}

/** The place in a time zone's id: "Stockholm" in Europe/Stockholm. None for UTC and zones without one. */
export function zoneCity(zone: string) {
  if (!zone.includes('/') || zone.startsWith('Etc/')) return null
  return zone.slice(zone.lastIndexOf('/') + 1).replaceAll('_', ' ')
}

export function trackingSummary({ showStreaks, timeZone }: Pick<ProgressSettings, 'showStreaks' | 'timeZone'>) {
  const city = zoneCity(timeZone)
  if (city) {
    return showStreaks
      ? t`Streaks shown. Your reading day ends at midnight in ${city}.`
      : t`Streaks hidden. Your reading day ends at midnight in ${city}.`
  }
  return showStreaks ? t`Streaks shown. Your reading day ends at midnight UTC.` : t`Streaks hidden. Your reading day ends at midnight UTC.`
}

export type AskChoice = 'never' | 'sometimes' | 'volumes'

/** One choice on screen, two switches on the wire: without the first, the second does nothing. */
export const askChoice = ({ enabled, volumes }: RatingPromptsSettings): AskChoice =>
  !enabled ? 'never' : volumes ? 'volumes' : 'sometimes'

/** Never leaves the second switch as it was. */
export const askSettings = (choice: AskChoice, { volumes }: RatingPromptsSettings): RatingPromptsSettings => ({
  enabled: choice !== 'never',
  volumes: choice === 'never' ? volumes : choice === 'volumes',
})

export function stoppedSummary({ autoHoldDays, autoDropDays }: ReadingStatusSettings) {
  if (autoHoldDays !== null && autoDropDays !== null) {
    return t`On hold after ${plural(autoHoldDays, { one: '# day', other: '# days' })}, dropped after ${plural(autoDropDays, { one: '# day', other: '# days' })}`
  }
  if (autoHoldDays !== null) return plural(autoHoldDays, { one: 'On hold after # day', other: 'On hold after # days' })
  if (autoDropDays !== null) return plural(autoDropDays, { one: 'Dropped after # day', other: 'Dropped after # days' })
  return t`Leave it as it is`
}

export function scoresSummary(precision: 'whole' | 'decimal', categories: string[]) {
  const how = precision === 'whole' ? t`Whole numbers` : t`One decimal`
  return categories.length > 0 ? `${how}, ${formatList(categories)}` : t`${how}, no breakdown`
}

export function kavitaSummary({ push, pull, live }: { push: boolean; pull: boolean; live: KavitaLiveStatus | undefined }) {
  if (pull && live === 'NotAdmin') return t`Needs a Kavita admin's key`
  if (pull && live === 'Unreachable') return t`Can't reach Kavita`
  if (push && pull) return t`Marks go both ways`
  if (push) return t`Marks sent to Kavita`
  return pull ? t`Marks taken from Kavita` : t`Off`
}

export function offlineSummary(records: Pick<OfflineChapter, 'bytes' | 'state'>[]) {
  const chapters = records.filter(({ state }) => state === 'saved' || state === 'stale')
  if (chapters.length === 0) return t`Nothing saved`
  const size = formatBytes(chapters.reduce((sum, chapter) => sum + chapter.bytes, 0))
  return plural(chapters.length, { one: `# chapter, ${size}`, other: `# chapters, ${size}` })
}
