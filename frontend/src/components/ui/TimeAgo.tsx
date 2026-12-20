import { VisuallyHidden } from '@mantine/core'
import { formatDateTime, formatRecentDate } from '../../format'
import { shortStamp } from './time'

export function TimeAgo({ value, className, tip }: { value: string | null | undefined; className?: string; tip?: string }) {
  if (!value || Number.isNaN(new Date(value).getTime())) return null
  const full = tip ?? formatDateTime(value)
  return <time dateTime={value} className={className} data-tip={full} data-tip-delay={300}> {shortStamp(value, formatRecentDate)} <VisuallyHidden>, {full}</VisuallyHidden> </time>
}
