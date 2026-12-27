import { SegmentedControl } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useRatingPromptsSettings, useSaveRatingPromptsSettings, type RatingPromptsSettings } from '../../api/hooks'
import { IconStar } from '../../lib/icons'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { askChoice, askSettings, type AskChoice } from '../../pages/settings/readingSummaries'
import { SettingRow } from './SettingRow'
import { SettingsRows, SettingsRowsState } from './SettingsRow'
import { useInstantSave } from './useInstantSave'

/** Whether Maki asks "how is it so far?" at a few points while you read a series. */
export function RatingPromptsSection() {
  const { t } = useLingui()
  const query = useRatingPromptsSettings()
  const { data } = query
  const { mutateAsync } = useSaveRatingPromptsSettings()
  // Both switches of the server in one save, so one Undo brings back both.
  const ask = useInstantSave<RatingPromptsSettings>({
    value: data ?? { enabled: true, volumes: false },
    save: (next) => mutateAsync(next),
  })

  return (
    <SettingsSection id="rating-prompts" title={<Trans>Ask how a series is going</Trans>} panelProps={{ p: 0 }}>
      <SettingsRowsState query={query} errorTitle={t`Couldn't load your rating prompt settings`} rows={1}>
        <SettingsRows>
          <SettingRow
            icon={IconStar}
            label={t`Ask how a series is going`}
            hint={
              <Trans>
                About ten chapters in, and when you catch up on a series that's still running. At most once a day,
                and never once you've rated it.
              </Trans>
            }
            cue={ask.cue}
            control={
              <SegmentedControl
                data={[
                  { value: 'never', label: t`Never` },
                  { value: 'sometimes', label: t`Now and then` },
                  { value: 'volumes', label: t`Also each volume` },
                ]}
                value={askChoice(ask.value)}
                onChange={(next) => ask.change(askSettings(next as AskChoice, ask.value))}
              />
            }
          />
        </SettingsRows>
      </SettingsRowsState>
    </SettingsSection>
  )
}
