import { QUALITY_TIER_COLOR, QUALITY_TIER_LABELS, type QualityTierName } from '../../../api/upgrades'
import { useLabel } from '../../../i18n-context'
import { LightBadge } from '../../series/lightMantine'

/** A kind of release as its badge, the way a chapter's file shows it. */
export function KindBadge({ tier }: { tier: QualityTierName }) {
  const renderLabel = useLabel()
  return <LightBadge color={QUALITY_TIER_COLOR[tier]}>{renderLabel(QUALITY_TIER_LABELS[tier])}</LightBadge>
}
