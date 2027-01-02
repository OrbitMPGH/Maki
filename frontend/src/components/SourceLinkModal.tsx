import { useMemo, useState } from 'react'
import { ActionIcon, Button, Group, Select, Skeleton, Stack, Text } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { useQueryClient } from '@tanstack/react-query'
import { Trans, useLingui } from '@lingui/react/macro'
import { ApiError } from '../api/client'
import { errorText } from '../api/errorText'
import { useResolveSourceUrl, useSourceSearch, type SourceInfo } from '../api/hooks'
import { englishSearchTitles } from '../api/titles'
import type { LocalizedTitle } from '../api/types'
import { useAuth } from '../auth/AuthProvider'
import { ensureCatalogGroup } from '../i18n'
import { IconExternalLink, IconPencil } from '../lib/icons'
import { retryableLazy } from '../lib/retryableLazy'
import type { WizardRequest } from '../pages/settings/ManageSourcesModal'
import { sourceHost } from '../sourceIcons'
import { LazyWindow } from './LazyOverlay'
import { HoverTooltip } from './series/HoverTooltip'
import { LightBadge } from './series/lightMantine'
import { EmptyState } from './ui/EmptyState'
import { ListError } from './ui/ListState'
import { Modal } from './ui/Modal'
import { ModalFooter, ModalHeading } from './ui/ModalShell'
import { MODAL_SIZE } from './ui/modalSizes'
import { Note } from './ui/Note'
import { Panel } from './ui/Panel'
import { SearchInput } from './ui/SearchInput'
import { SeriesLine } from './ui/SeriesLine'

const LazyManageSourcesModal = retryableLazy(() =>
  Promise.all([import('../pages/settings/ManageSourcesModal'), ensureCatalogGroup('settings')]).then(([m]) => ({
    default: m.ManageSourcesModal,
  })),
)

/** On-demand modal for searching or pasting a source URL to link to a series. */
export function SourceLinkModal({
  opened,
  onClose,
  seriesTitle,
  altTitles,
  sources,
  unmappedSources,
  linking,
  onLink,
}: {
  opened: boolean
  onClose: () => void
  seriesTitle: string
  altTitles: LocalizedTitle[]
  sources: SourceInfo[] | undefined
  unmappedSources: SourceInfo[] | undefined
  linking: boolean
  onLink: (sourceName: string, sourceSeriesId: string, url: string) => void
}) {
  const { t } = useLingui()
  const { can } = useAuth()
  const queryClient = useQueryClient()
  const [sourceName, setSourceName] = useState<string | null>(() => unmappedSources?.[0]?.name ?? null)
  const [query, setQuery] = useState(seriesTitle)
  const otherEnglishTitles = useMemo(() => englishSearchTitles(altTitles, seriesTitle), [altTitles, seriesTitle])
  const [debounced] = useDebouncedValue(query, 400)
  // A pasted URL bypasses search: the backend maps it to a source + series id.
  const pastedUrl = /^https?:\/\//i.test(debounced.trim()) ? debounced.trim() : ''
  const {
    data: results,
    isFetching,
    error: searchError,
    refetch: searchAgain,
  } = useSourceSearch(sourceName ?? '', pastedUrl ? '' : debounced)
  const {
    data: resolved,
    isFetching: resolving,
    error: resolveError,
  } = useResolveSourceUrl(pastedUrl)
  // No source knows the pasted address: an admin can set the site up as a custom source right here,
  // or fix the one that already reads that host but whose series template didn't match.
  const [setupSite, setSetupSite] = useState<WizardRequest | null>(null)
  const searching = (isFetching && !results?.length) || (resolving && !resolved)
  const unrecognised = resolveError instanceof ApiError && resolveError.code === 'error.search.noSourceRecognizesUrl'
  const pastedHost = pastedUrl ? sourceHost(pastedUrl) : null
  const ownerOfHost = pastedHost
    ? sources?.find((s) => s.custom && sourceHost(s.baseUrl) === pastedHost) ?? null
    : null

  return (
    <>
      <Modal
        opened={opened}
        onClose={onClose}
        title={<ModalHeading title={t`Link a source`} />}
        size={MODAL_SIZE.default}
      >
        <Stack>
          <Group grow>
            <Select
              label={t`Source`}
              data={unmappedSources?.map((s) => ({ value: s.name, label: s.displayName })) ?? []}
              value={sourceName}
              onChange={setSourceName}
            />
            <SearchInput
              label={t`Search or paste a series URL`}
              value={query}
              onClear={() => setQuery('')}
              onChange={(e) => setQuery(e.currentTarget.value)}
            />
          </Group>
          {otherEnglishTitles.length > 0 && (
            <Group gap={6} wrap="wrap">
              <Text size="xs" c="var(--ink-3)">
                <Trans>Search for</Trans>
              </Text>
              {[seriesTitle, ...otherEnglishTitles].map((title) => (
                <Button
                  key={title}
                  size="compact-xs"
                  variant={query.trim() === title ? 'light' : 'default'}
                  onClick={() => setQuery(title)}
                  maw="100%"
                >
                  <Text span size="xs" truncate>
                    {title}
                  </Text>
                </Button>
              ))}
            </Group>
          )}
          <Stack gap="xs" aria-busy={searching || undefined}>
            {/* Framed like the results and as many as a search usually brings, so the dialog is at
                its full height before they land. */}
            {searching &&
              Array.from({ length: 6 }, (_, i) => (
                <Panel key={i} p="xs" aria-hidden>
                  <Group wrap="nowrap">
                    <Skeleton w={48} h={72} radius="var(--radius-thumb)" />
                    <Stack gap={6} style={{ flex: 1 }}>
                      <Skeleton height={12} width="60%" radius="sm" />
                      <Skeleton height={10} width="85%" radius="sm" />
                    </Stack>
                  </Group>
                </Panel>
              ))}
            {pastedUrl && resolved && (
              <Panel p="xs">
                <SeriesLine
                  size="lg"
                  data-card="xs"
                  title={resolved.title}
                  coverUrl={resolved.coverUrl ?? undefined}
                  onOpen={() => onLink(resolved.sourceName, resolved.sourceSeriesId, resolved.url)}
                  meta={[resolved.url]}
                  pills={<LightBadge color="var(--neutral)">{resolved.displayName}</LightBadge>}
                />
              </Panel>
            )}
            {pastedUrl && resolveError && (
              <Note tone="danger" role="alert">
                {errorText(resolveError)}
              </Note>
            )}
            {pastedUrl && unrecognised && can('Admin') && (
              <Group>
                {ownerOfHost?.custom ? (
                  <Button
                    size="xs"
                    variant="default"
                    leftSection={<IconPencil size={16} />}
                    onClick={() => setSetupSite({ editId: ownerOfHost.custom!.id })}
                  >
                    <Trans>Edit {ownerOfHost.displayName}</Trans>
                  </Button>
                ) : (
                  <Button size="xs" variant="default" onClick={() => setSetupSite({ setupUrl: pastedUrl })}>
                    <Trans>Set up this site as a source</Trans>
                  </Button>
                )}
              </Group>
            )}
            {!searching && !pastedUrl && !results && searchError && (
              <ListError title={t`Couldn't search for that title`} error={searchError} onRetry={searchAgain} />
            )}
            {!searching &&
              !pastedUrl &&
              results?.map((r) => (
                <Panel key={r.sourceSeriesId} p="xs">
                  <SeriesLine
                    size="lg"
                    data-card="xs"
                    title={r.title}
                    coverUrl={r.coverUrl ?? undefined}
                    onOpen={() => sourceName && onLink(sourceName, r.sourceSeriesId, r.url)}
                    meta={[r.url]}
                    end={
                      r.url && (
                        <HoverTooltip label={t`Open the page to check it's the right series`}>
                          <ActionIcon
                            component="a"
                            href={r.url}
                            target="_blank"
                            rel="noreferrer"
                            variant="subtle"
                            aria-label={t`Open source page`}
                          >
                            <IconExternalLink size={16} />
                          </ActionIcon>
                        </HoverTooltip>
                      )
                    }
                  />
                </Panel>
              ))}
            {sourceName && debounced.trim().length > 1 && results?.length === 0 && !isFetching && (
              <EmptyState compact mood="asleep" title={t`No results.`} />
            )}
          </Stack>
        </Stack>
        <ModalFooter status={linking ? <Trans>Linking and listing chapters…</Trans> : undefined}>
          <Button variant="default" onClick={onClose}>
            <Trans>Close</Trans>
          </Button>
        </ModalFooter>
      </Modal>
      <LazyWindow>
        {can('Admin') && setupSite !== null && (
          <LazyManageSourcesModal
            opened
            onClose={() => setSetupSite(null)}
            wizard={setupSite}
            closeWithWizard
            // The failed resolve is asked again, so the Link a source modal offers the new source.
            onCustomSaved={() => void queryClient.invalidateQueries({ queryKey: ['resolve-source', pastedUrl] })}
          />
        )}
      </LazyWindow>
    </>
  )
}
