import { t as now } from '@lingui/core/macro'
import type { WeeklyReason } from '../../api/discoverWeekly'

/**
 * One line saying why, in the reader's language. Never names ranking or seeds. `short` keeps a long
 * series title from pushing the point of the sentence off a phone's two lines.
 */
export function weeklyReasonText(reason: WeeklyReason | null, short = false): string {
  if (!reason) return now`Close to what you read`
  const { title, term } = reason
  switch (reason.key) {
    case 'feel':
      return title ? now`Feels like ${title}` : now`Close to what you read`
    case 'coread':
      if (title && short) return now`Fans of ${title}`
      return title ? now`Readers who finished ${title} finished this too` : now`Close to what you read`
    case 'theme':
      return term && title ? now`${term}, like ${title}` : term ? now`More ${term}` : now`Close to what you read`
    case 'readers':
      return title ? now`Readers of ${title} also read this` : now`Read by people with a shelf like yours`
    default:
      return now`Close to what you read`
  }
}
