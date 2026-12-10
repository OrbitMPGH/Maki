import { VisuallyHidden } from '@mantine/core'
import { formatDateTime, formatRecentDate } from '../../format'
import { relativeTime, yesterday } from './time'

const DAY = 24 * 60 * 60 * 1000

function shortWhen(iso: string): string {
  const age = Math.abs(Date.now() - new Date(iso).getTime())
  if (age >= 7 * DAY) return formatRecentDate(iso)
  // 36 to 48 hours rounds to "2 days ago" in the long form, which sat between "yesterday" and "2d ago".
  if (age >= DAY && age < 2 * DAY) return yesterday()
  return relativeTime(iso, 'narrow')
}

/**
 * A row's timestamp: "3m ago", "yesterday", then a short date, with the full date and time on hover
 * and as hidden text for screen readers. The hover goes through TipLayer, so a long table mounts no
 * tooltip per row. `tip` replaces the hover text ("Failed at ...").
 */
export function TimeAgo({ value, className, tip }: { value: string | null | undefined; className?: string; tip?: string }) {
  if (!value || Number.isNaN(new Date(value).getTime())) return null
  const full = formatDateTime(value)
  return (
    <time dateTime={value} className={className} data-tip={tip ?? full} data-tip-delay={300}>
      {shortWhen(value)}
      <VisuallyHidden>, {full}</VisuallyHidden>
    </time>
  )
}
