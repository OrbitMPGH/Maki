import { useState } from 'react'
import { SegmentedControl } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useCategoryLabel, useRatingSettings, useSaveRatingSettings } from '../../api/ratings'
import type { RatingPrecision } from '../../lib/rating'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { RatingCategoriesModal } from './RatingCategoriesModal'
import { SettingRow } from './SettingRow'
import { SettingsRows } from './SettingsRow'
import { useInstantSave } from './useInstantSave'
import { SettingsSummary } from '../../pages/settings/SettingsGroup'
import { scoresSummary } from '../../pages/settings/readingSummaries'
import { IconListCheck, IconStar, IconStarFilled } from '../../lib/icons'
import { formatList } from '../../format'

/** How precise ratings are, and which categories the rating breakdown asks about. */
export function RatingsSection() {
  const { t } = useLingui()
  const { settings, ...query } = useRatingSettings()
  const { data } = query
  const { mutateAsync } = useSaveRatingSettings({ silent: true })
  const label = useCategoryLabel()
  const [editing, setEditing] = useState(false)
  const enabled = settings.categories.filter((c) => c.enabled).map(label)
  const precision = useInstantSave<RatingPrecision>({
    value: settings.precision,
    save: (next) => mutateAsync({ precision: next }),
  })

  return (
    <SettingsSection
      id="ratings"
      title={<Trans>Scores</Trans>}
      icon={IconStarFilled}
      summary={<SettingsSummary query={query}>{() => scoresSummary(precision.value, enabled)}</SettingsSummary>}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          icon={IconStar}
          label={t`Rating precision`}
          hint={t`Trackers that only take whole numbers get the rounded score.`}
          cue={precision.cue}
          disabled={!data}
          control={
            <SegmentedControl
              data={[
                { value: 'whole', label: t`Whole numbers` },
                { value: 'decimal', label: t`One decimal` },
              ]}
              value={precision.value}
              onChange={(next) => precision.change(next as RatingPrecision)}
            />
          }
        />
        <SettingRow
          icon={IconListCheck}
          label={t`Breakdown categories`}
          disabled={!data}
          value={enabled.length > 0 ? formatList(enabled) : t`None selected`}
          onOpen={() => setEditing(true)}
        />
      </SettingsRows>
      <RatingCategoriesModal opened={editing} onClose={() => setEditing(false)} />
    </SettingsSection>
  )
}
