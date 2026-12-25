import { DrillSwitch } from './ui/DrillControls'
import { useState } from 'react'
import { Button, Group, Stack, Text } from '@mantine/core'
import { IconDownload } from '../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { RatingImportModal } from './RatingImportModal'
import { useScrobblePreferences, type ScrobbleConnection } from '../api/hooks'

/**
 * Per-tracker sync toggles ("scrobble reading" / "import reading progress" / "sync ratings" / "use
 * anime for taste" / "use manga list for recommendations") plus the rating-import action, shown under each site block in Settings. Toggles save immediately; import
 * needs a live connection. `connection` is undefined until the scrobble status loads.
 *
 * The anime toggle only appears on trackers that can serve an anime list, which the server says.
 * It exists because a reader who scrobbles to two trackers has the same watch history on both, and
 * turning one off is how they stop the duplicate from reaching the recommender at all.
 */
export function TrackerSyncControls({
  service,
  label,
  connection,
}: {
  service: string
  label: string
  connection: ScrobbleConnection | undefined
}) {
  const prefs = useScrobblePreferences()
  const [importOpen, setImportOpen] = useState(false)
  const { t } = useLingui()

  const reading = connection?.syncReading ?? true
  const ratings = connection?.syncRatings ?? true
  const animeList = connection?.animeList ?? false
  const anime = connection?.animeSignals ?? true
  const mangaList = connection?.mangaList ?? false
  const soFar = connection?.syncSoFar ?? false
  const importProgress = connection?.importProgress ?? false
  const connected = connection?.connected ?? false

  const setPref = (patch: {
    reading?: boolean
    ratings?: boolean
    anime?: boolean
    soFar?: boolean
    mangaList?: boolean
    importProgress?: boolean
  }) =>
    prefs.mutate({
      service,
      reading: patch.reading ?? reading,
      ratings: patch.ratings ?? ratings,
      // Only for trackers that have an anime list. Sending it for the rest would write a setting
      // nothing reads, and the request is the same shape for every block otherwise.
      anime: animeList ? patch.anime ?? anime : undefined,
      soFar: patch.soFar,
      mangaList: patch.mangaList,
      importProgress: patch.importProgress,
    })

  return (
    <Stack gap={6} mt={4}>
      <div className="tracker-sync-switches">
        <DrillSwitch
          size="xs"
          label={t`Scrobble reading`}
          checked={reading}
          disabled={prefs.isPending || !connection}
          onChange={(checked) => setPref({ reading: checked })}
        />
        <DrillSwitch
          size="xs"
          label={t`Import reading progress`}
          hint={t`Each sync marks every chapter up to the number on ${label} as read, without adding to your reading stats.`}
          checked={importProgress}
          disabled={prefs.isPending || !connection}
          onChange={(checked) => setPref({ importProgress: checked })}
        />
        <DrillSwitch
          size="xs"
          label={t`Sync ratings`}
          checked={ratings}
          disabled={prefs.isPending || !connection}
          onChange={(checked) => setPref({ ratings: checked })}
        />
        <DrillSwitch
          size="xs"
          label={t`Also sync "so far" ratings`}
          checked={ratings && soFar}
          disabled={prefs.isPending || !connection || !ratings}
          onChange={(checked) => setPref({ soFar: checked })}
        />
        <DrillSwitch
          size="xs"
          label={t`Use manga list for recommendations`}
          hint={t`Titles you read there shape your recommendations and stop being recommended, without being added to your library.`}
          checked={mangaList}
          disabled={prefs.isPending || !connection}
          onChange={(checked) => setPref({ mangaList: checked })}
        />
        {animeList && (
          <DrillSwitch
            size="xs"
            label={t`Use anime for recommendation taste`}
            hint={t`Lets Discover learn from your anime list as well as your manga list.`}
            checked={anime}
            disabled={prefs.isPending || !connection}
            onChange={(checked) => setPref({ anime: checked })}
          />
        )}
      </div>
      <Group gap="xs">
        <Button
          size="xs"
          variant="light"
          leftSection={<IconDownload size={16} />}
          disabled={!connected}
          onClick={() => setImportOpen(true)}
        >
          <Trans>Import ratings</Trans>
        </Button>
        {!connected && (
          <Text size="xs" c="var(--ink-3)">
            <Trans>Connect on the Scrobble page to sync and import.</Trans>
          </Text>
        )}
      </Group>
      <RatingImportModal
        service={service}
        label={label}
        opened={importOpen}
        onClose={() => setImportOpen(false)}
      />
    </Stack>
  )
}
