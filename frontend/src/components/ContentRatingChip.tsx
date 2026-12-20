import { useLingui } from '@lingui/react/macro'
import { useLabel } from '../i18n-context'
import { contentRatingVisual } from './ui/status'
import { Tooltip } from './ui/Tooltip'

export function ContentRatingChip({ rating }: { rating: string | null | undefined }) {
  const { t } = useLingui()
  const label = useLabel()
  const visual = contentRatingVisual(rating ?? null)
  if (!visual) return null
  return <Tooltip label={t`Content rating`}><span className="series-hero-status" data-content-rating={rating}><visual.Icon size={13} /> {label(visual.label)}</span></Tooltip>
}
