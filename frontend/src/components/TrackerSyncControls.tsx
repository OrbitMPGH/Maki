import { DrillSwitch } from './ui/DrillControls'
import { useState } from 'react'
import { Button, Group, Stack, Text } from '@mantine/core'
import { IconDownload } from '../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { RatingImportModal } from './RatingImportModal'
import { useScrobblePreferences, type ScrobbleConnection } from '../api/hooks'

export function TrackerSyncControls({ service, label, connection }:  { service: string; label: string; connection: ScrobbleConnection | undefined }) {
  const prefs = useScrobblePreferences()
  const [importOpen, setImportOpen] = useState(false)
  const { t } = useLingui()
  const reading = connection?.syncReading ?? true
  const ratings = connection?.syncRatings ?? true
  const animeList = connection?.animeList ?? false
  const anime = connection?.animeSignals ?? true
  const soFar = connection?.syncSoFar ?? false
  const connected = connection?.connected ?? false
  const setPref = (patch: { reading?: boolean; ratings?: boolean; anime?: boolean; soFar?: boolean }) =>
    prefs.mutate({ service, reading: patch.reading ?? reading, ratings: patch.ratings ?? ratings, anime: animeList ? patch.anime ?? anime : undefined, soFar: patch.soFar })
  return (
    <Stack gap={6} mt={4}>
      <div className="tracker-sync-switches">
        <DrillSwitch size="xs" label={t`Scrobble reading`} checked={reading} disabled={prefs.isPending || !connection} onChange={(checked) => setPref({ reading: checked })} />
        <DrillSwitch size="xs" label={t`Sync ratings`} checked={ratings} disabled={prefs.isPending || !connection} onChange={(checked) => setPref({ ratings: checked })} />
        <DrillSwitch
          size="xs" label={t`Also sync "so far" ratings`} checked={ratings && soFar} disabled={prefs.isPending || !connection || !ratings}
          onChange={(checked) => setPref({ soFar: checked })}
        />
        {animeList && (
          <DrillSwitch
            size="xs" label={t`Use anime for recommendation taste`} hint={t`Lets Discover learn from your anime list as well as your manga list.`}
            checked={anime} disabled={prefs.isPending || !connection} onChange={(checked) => setPref({ anime: checked })}
          />
        )}
      </div>
      <Group gap="xs">
        <Button size="xs" variant="light" leftSection={<IconDownload size={16} />} disabled={!connected} onClick={() => setImportOpen(true)}><Trans>Import ratings</Trans></Button>
        {!connected && (<Text size="xs" c="var(--ink-3)"><Trans>Connect on the Scrobble page to sync and import.</Trans></Text>)}
      </Group>
      <RatingImportModal service={service} label={label} opened={importOpen} onClose={() => setImportOpen(false)} />
    </Stack>
  )
}
