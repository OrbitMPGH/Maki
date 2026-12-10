import { VisuallyHidden } from '@mantine/core'
import { formatDateTime, formatRecentDate } from '../../format'
import { shortStamp } from './time'

/**
 * A row's timestamp: "3m ago", "yesterday", then a short date, with the full date and time on hover
 * and as hidden text for screen readers. The hover goes through TipLayer, so a long table mounts no
 * tooltip per row. `tip` replaces the hover and hidden text ("Failed at ...").
 */
export function TimeAgo({ value, className, tip }: { value: string | null | undefined; className?: string; tip?: string }) {
  if (!value || Number.isNaN(new Date(value).getTime())) return null
  const full = tip ?? formatDateTime(value)
  return (
    <time dateTime={value} className={className} data-tip={full} data-tip-delay={300}>
      {shortStamp(value, formatRecentDate)}
      <VisuallyHidden>, {full}</VisuallyHidden>
    </time>
  )
}
