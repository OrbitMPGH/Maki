import { Box, Button, Group, Skeleton, Stack, Text } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconPhotoScan } from '../../lib/icons'
import { useImageCache, useRebuildImageCache } from '../../api/hooks'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { Panel } from '../../components/ui/Panel'
import { Note } from '../../components/ui/Note'
import { ListError } from '../../components/ui/ListState'
import { bytes } from './shared'

export function CachePanel() {
  const { t } = useLingui()
  const cache = useImageCache()
  const rebuild = useRebuildImageCache()

  return (
    <Stack gap="sm">
      <SectionHeader icon={IconPhotoScan} title={t`Image cache and backups`} />
      <Panel p="md">
      {cache.isError && !cache.data && (
        <Box mb="md">
          <ListError
            title={t`Couldn't load the image cache size`}
            error={cache.error}
            onRetry={cache.refetch}
            retrying={cache.isFetching}
          />
        </Box>
      )}
      <Group justify="space-between" align="center" gap="lg">
        {(cache.data || cache.isPending) && (
          <div className="health-facts" aria-busy={cache.isPending || undefined}>
            {(
              [
                [t`Posters`, cache.data && bytes(cache.data.usage.coverBytes, t`Missing`)],
                [t`Thumbnails`, cache.data && bytes(cache.data.usage.thumbnailBytes, t`Missing`)],
                [t`Missing posters`, cache.data?.usage.coversMissing],
              ] as const
            ).map(([label, fact]) => (
              <div key={label}>
                <Text size="xs" c="var(--ink-4)">
                  {label}
                </Text>
                <Text size="sm" c="var(--ink-2)" fw={600} mt={2}>
                  {cache.data ? (
                    fact
                  ) : (
                    <Skeleton
                      component="span"
                      display="inline-block"
                      h={14}
                      w={56}
                      className="health-fact-skeleton"
                      style={{ verticalAlign: 'middle' }}
                    />
                  )}
                </Text>
              </div>
            ))}
          </div>
        )}
        <Group gap="xs" className="health-cache-actions">
          <Button
            variant="default"
            loading={rebuild.isPending || cache.data?.status.running}
            onClick={() => rebuild.mutate(false)}
          >
            <Trans>Rebuild missing images</Trans>
          </Button>
          <Button component={Link} to="/settings?tab=system" variant="default">
            <Trans>Backup and cache tools</Trans>
          </Button>
        </Group>
      </Group>
      {(cache.error ?? rebuild.error) && (
        <Note tone="danger" role="alert" mt>
          {(cache.error ?? rebuild.error)?.message}
        </Note>
      )}
      </Panel>
    </Stack>
  )
}
