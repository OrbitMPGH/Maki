import { Slider, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useScoreShares } from '../api/hooks'
import { formatFixedDecimal } from '../format'

export const RATING_STOPS = [0, 6.5, 6.8, 7, 7.2, 7.4, 7.6, 7.8, 8, 8.3, 8.6, 9]

export function ratingStopIndex(value: number): number {
  if (value <= 0) return 0
  let best = 1
  for (let i = 2; i < RATING_STOPS.length; i++) { if (Math.abs(RATING_STOPS[i] - value) < Math.abs(RATING_STOPS[best] - value)) best = i }
  return best
}

export function MinRatingSlider({ value, onChange, heading = true }:  { value: number; onChange: (value: number) => void; heading?: boolean }) {
  const { t, i18n } = useLingui()
  const { data: shares } = useScoreShares()
  const index = ratingStopIndex(value)
  const shareLabel = (rating: number): string | null => {
    const share = shares?.atOrAbove[Math.round(rating * 10)]
    if (rating <= 0 || share == null) return null
    const pct = i18n.number(Math.max(1, Math.round(share)) / 100, { style: 'percent' })
    return t`Top ${pct} of popular series`
  }
  const stars = (rating: number) => `★ ${formatFixedDecimal(rating, 1)}`
  const ratingLabel = value > 0 ? stars(value) : t`any`
  const share = shareLabel(value)
  const markAt = (rating: number) => RATING_STOPS.indexOf(rating)
  return (
    <div>
      {heading && (<Text size="sm" fw={500} mb={4}><Trans>Minimum rating: {ratingLabel}</Trans></Text>)}
      <Slider
        thumbLabel={t`Minimum rating`} min={0} max={RATING_STOPS.length - 1} step={1} value={index} onChange={(i) => onChange(RATING_STOPS[i])}
        label={(i) => {
          const rating = RATING_STOPS[i]
          if (rating <= 0) return t`any`
          const stopShare = shareLabel(rating)
          return stopShare ? `${stars(rating)} · ${stopShare}` : stars(rating)
        }}
        thumbProps={{ 'aria-valuetext': share ? `${ratingLabel}, ${share}` : ratingLabel }}
        marks={[{ value: 0, label: t`any` }, { value: markAt(7), label: '7' }, { value: markAt(8), label: '8' }, { value: markAt(9), label: '9' },]}
      />
      <Text size="xs" c="var(--ink-3)" mt="xl" mb="sm" aria-hidden> {share ?? ' '} </Text>
    </div>
  )
}
