import { Switch } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useRatingPromptsSettings, useSaveRatingPromptsSettings } from '../../api/hooks'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { EmptyState } from '../ui/EmptyState'
import { ListError, SkeletonRows, listState } from '../ui/ListState'
import { SettingRow } from './SettingRow'
import { SettingsRows } from './SettingsRow'
import { useInstantSave } from './useInstantSave'

/** Whether Maki asks "how is it so far?" at a few points while you read a series. */
export function RatingPromptsSection() {
  const { t } = useLingui()
  const query = useRatingPromptsSettings()
  const { data } = query
  const { mutateAsync } = useSaveRatingPromptsSettings()
  const enabled = useInstantSave({ value: data?.enabled ?? true, save: (next) => mutateAsync({ enabled: next }) })
  const volumes = useInstantSave({ value: data?.volumes ?? false, save: (next) => mutateAsync({ volumes: next }) })

  if (!data) {
    const phase = listState(query)
    return (
      <SettingsSection id="rating-prompts" title={<Trans>Rating prompts</Trans>}>
        {phase === 'error' ? (
          <ListError
            title={t`Couldn't load your rating prompt settings`}
            error={query.error}
            onRetry={query.refetch}
            retrying={query.isFetching}
          />
        ) : phase === 'offline' ? (
          <EmptyState compact title={t`Not available offline`} />
        ) : (
          <div className="delayed-fallback" aria-busy>
            <SkeletonRows rows={2} height={44} gap={12} />
          </div>
        )}
      </SettingsSection>
    )
  }

  return (
    <SettingsSection id="rating-prompts" title={<Trans>Rating prompts</Trans>} panelProps={{ p: 0 }}>
      <SettingsRows>
        <SettingRow
          label={t`Ask how a series is going while I read it`}
          hint={
            <Trans>
              About ten chapters in, and when you catch up on a series that's still running. At most once a day,
              and never once you've rated it.
            </Trans>
          }
          cue={enabled.cue}
          control={<Switch checked={enabled.value} onChange={(e) => enabled.change(e.currentTarget.checked)} />}
        />
        <SettingRow
          label={t`Also ask at the end of each volume`}
          cue={volumes.cue}
          disabled={!enabled.value && t`Needs the question above.`}
          control={<Switch checked={volumes.value} onChange={(e) => volumes.change(e.currentTarget.checked)} />}
        />
      </SettingsRows>
    </SettingsSection>
  )
}
