import { Trans, useLingui } from '@lingui/react/macro'
import { Slider, Text } from '@mantine/core'
import { formatFixedDecimal } from '../../format'

/**
 * The recommender's two dials, obscurity and variety. Two grid cells rather than one block so the
 * caller's grid lays them out beside its own sliders.
 */
export function RecommenderDials({
  obscurity,
  setObscurity,
  diversity,
  setDiversity,
}: {
  obscurity: number
  setObscurity: (value: number) => void
  diversity: number
  setDiversity: (value: number) => void
}) {
  const { t } = useLingui()
  const obscurityDisplay = formatFixedDecimal(obscurity, 2)
  const diversityDisplay = formatFixedDecimal(diversity, 2)

  return (
    <>
      <div style={{ marginBottom: 'var(--mantine-spacing-xl)' }}>
        <Text size="sm" fw={600} mb={4}>
          {obscurity === 0 ? (
            <Trans>Obscurity: balanced</Trans>
          ) : obscurity > 0 ? (
            <Trans>Obscurity: hidden gems (+{obscurityDisplay})</Trans>
          ) : (
            <Trans>Obscurity: mainstream ({obscurityDisplay})</Trans>
          )}
        </Text>
        <Slider
          thumbLabel={t`Obscurity`}
          min={-1}
          max={1}
          step={0.25}
          value={obscurity}
          onChange={setObscurity}
          label={(v) => (v === 0 ? t`Balanced` : v > 0 ? t`Obscure` : t`Popular`)}
          marks={[
            { value: -1, label: t`Popular` },
            { value: 0 },
            { value: 1, label: t`Gems` },
          ]}
          color="var(--brand)"
        />
      </div>
      <div style={{ marginBottom: 'var(--mantine-spacing-xl)' }}>
        <Text size="sm" fw={600} mb={4}>
          {diversity === 0 ? (
            <Trans>Variety: closest matches</Trans>
          ) : (
            <Trans>Variety: spread out ({diversityDisplay})</Trans>
          )}
        </Text>
        <Slider
          thumbLabel={t`Variety`}
          min={0}
          max={1}
          step={0.1}
          value={diversity}
          onChange={setDiversity}
          label={(v) => (v === 0 ? t`Closest` : formatFixedDecimal(v, 1))}
          marks={[
            { value: 0, label: t`Closest` },
            { value: 0.5 },
            { value: 1, label: t`Varied` },
          ]}
          color="var(--brand)"
        />
      </div>
    </>
  )
}
