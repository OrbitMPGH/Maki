import { Badge, Button, Group, Stack, Table, Text, VisuallyHidden } from '@mantine/core'
import { notifications } from '../lib/toast'
import { useCallback, useEffect, useState } from 'react'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { i18n } from '@lingui/core'
import { t as now } from '@lingui/core/macro'
import { useGrabRelease, useReleaseSearch } from '../api/hooks'
import { ApiError } from '../api/client'
import { DIRECT_PROTOCOL } from '../api/directReleases'
import {
  QUALITY_TIER_COLOR,
  QUALITY_TIER_LABELS,
  SPAN_VERDICT_COLOR,
  SPAN_VERDICT_LABELS,
  proposalCountsText,
  proposalReasonLabel,
  releaseSpanText,
  spanVerdictKey,
} from '../api/upgrades'
import { useLabel } from '../i18n-context'
import { formatBytes } from '../format'
import { SearchInput } from './ui/SearchInput'
import { IconArrowUp } from '../lib/icons'
import { EmptyState } from './ui/EmptyState'
import { Modal } from './ui/Modal'
import { ListError } from './ui/ListState'
import { ModalFooter, ModalHeading, ModalNote } from './ui/ModalShell'
import { MODAL_SIZE } from './ui/modalSizes'
import { Panel } from './ui/Panel'
import { TableSkeleton } from './ui/TableSkeleton'
import { Tooltip } from './ui/Tooltip'

const INDEXER_SETTINGS = '/settings?tab=downloads&s=indexer'

function seedHealth(seeders: number | null, belowMinimum: boolean): 'ok' | 'warn' | 'danger' {
  if (!seeders) return 'danger'
  return belowMinimum || seeders < 5 ? 'warn' : 'ok'
}

function listText(parts: string[]): string {
  return typeof Intl.ListFormat === 'function'
    ? new Intl.ListFormat(i18n.locale || undefined).format(parts)
    : parts.join(', ')
}

const FIRST_ANSWER_MS = 200

export function ReleaseSearchModal({
  seriesId,
  opened,
  onClose,
  titles = [],
}: {
  seriesId: number
  opened: boolean
  onClose: () => void
  /** The series title first, then alt titles; each gets a button that searches for it. */
  titles?: string[]
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [input, setInput] = useState('')
  const [manualQuery, setManualQuery] = useState<string | undefined>(undefined)
  const { data, isFetching, error, refetch } = useReleaseSearch(seriesId, opened, manualQuery)
  const releases = data?.releases
  const grab = useGrabRelease()
  // The answer that no indexer is set up is there at once, and its window is a small one. The window waits
  // this long for it, so it never opens at one size and changes to the other.
  const [held, setHeld] = useState(true)
  useEffect(() => {
    if (!opened) return setHeld(true)
    const timer = window.setTimeout(() => setHeld(false), FIRST_ANSWER_MS)
    return () => window.clearTimeout(timer)
  }, [opened])
  useEffect(() => {
    if (opened && !isFetching) setHeld(false)
  }, [opened, isFetching])
  const noIndexer = error instanceof ApiError && error.code === 'error.release.indexerNotConfigured'
  const resultCount = releases?.length ?? 0
  const sourceCount = new Set(releases?.map((r) => r.indexer)).size
  const tried = data?.tried ?? []
  const triedList = listText(tried)
  const minSeeders = data?.minSeeders ?? 1

  // Start each open with an automatic search; mirror whatever query was actually used
  // (the backend may have loosened it) into the input so the user can tweak it.
  useEffect(() => {
    if (opened) {
      setManualQuery(undefined)
      setInput('')
    }
  }, [opened, seriesId])
  useEffect(() => {
    if (data) {
      setInput(data.query)
    }
  }, [data])

  const searchFor = (query: string) => {
    const q = query.trim()
    if (!q) return
    // The same query again changes nothing to fetch, so after a failure it has to be asked for.
    if (q === manualQuery && error) void refetch()
    else setManualQuery(q)
  }
  const search = () => searchFor(input)

  // The size of the window while it searched, which it keeps whatever the answer is.
  const [waited, setWaited] = useState<number>()
  const noteWaited = useCallback((table: HTMLDivElement | null) => {
    if (table) setWaited(table.offsetHeight)
  }, [])

  return (
    <Modal
      opened={opened && !held}
      onClose={onClose}
      size={noIndexer ? MODAL_SIZE.default : MODAL_SIZE.xwide}
      phone="full"
      title={
        <ModalHeading
          title={<Trans>Search releases</Trans>}
        />
      }
    >
      {noIndexer ? (
        <EmptyState
          compact
          mood="asking"
          title={t`No indexer set up`}
          description={<Trans>Maki searches releases through Prowlarr or Jackett.</Trans>}
          actionLabel={t`Set up an indexer`}
          actionTo={INDEXER_SETTINGS}
        />
      ) : (
        <Stack gap="md">
          <Group gap="xs" wrap="nowrap">
            <SearchInput
              style={{ flex: 1 }}
              aria-label={t`Search query`}
              placeholder={t`Search query`}
              value={input}
              onClear={() => setInput('')}
              onChange={(e) => setInput(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === 'Enter') {
                  search()
                }
              }}
              disabled={isFetching}
            />
            <Button variant="default" onClick={search} disabled={isFetching || !input.trim()}>
              <Trans>Search</Trans>
            </Button>
          </Group>

          {titles.length > 1 && (
            <Group gap={6} mt={-6}>
              <Text size="xs" c="var(--ink-3)">
                <Trans>Use title:</Trans>
              </Text>
              {titles.map((title) => (
                <Button
                  key={title}
                  size="compact-xs"
                  variant={input.trim() === title ? 'light' : 'default'}
                  disabled={isFetching}
                  onClick={() => {
                    setInput(title)
                    searchFor(title)
                  }}
                >
                  {title}
                </Button>
              ))}
            </Group>
          )}

          {isFetching && (
            <div ref={noteWaited}>
              <TableSkeleton columns={6} rows={5} />
            </div>
          )}

          {error && !isFetching && (
            <Stack justify="center" mih={waited}>
              <ListError title={t`Couldn't search for releases`} error={error} onRetry={refetch} />
            </Stack>
          )}

          {data?.indexerFailed && !isFetching && (
            <ModalNote tone="warn">
              <Trans>The indexer did not answer. These are the releases your linked sources have.</Trans>
            </ModalNote>
          )}

          {releases && releases.length === 0 && !isFetching && (
            <Stack justify="center" mih={waited}>
              <EmptyState
                compact
                mood="asleep"
                title={t`No releases found`}
                description={tried.length > 1 ? <Trans>Searched for {triedList}.</Trans> : undefined}
              />
            </Stack>
          )}

          {releases && releases.length > 0 && !isFetching && (
            <Panel p={0} className="table-panel">
              <Table.ScrollContainer minWidth={720}>
                <Table className="panel-table ops-table">
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th><Trans>Title</Trans></Table.Th>
                      <Table.Th><Trans>Source</Trans></Table.Th>
                      <Table.Th><Trans>Size</Trans></Table.Th>
                      <Table.Th><Trans>Seeds</Trans></Table.Th>
                      <Table.Th><Trans>Upgrade</Trans></Table.Th>
                      <Table.Th><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody>
                    {releases.map((r) => {
                      const { parsed, ...release } = r
                      const { title, indexer, infoUrl, size, seeders } = release
                      const spanText = parsed ? releaseSpanText(parsed.span) : null
                      const verdictKey = parsed ? spanVerdictKey(parsed) : null
                      const relatedTitle = parsed?.rivalTitle
                      const direct = release.protocol === DIRECT_PROTOCOL
                      const belowMinimum = seeders != null && seeders < minSeeders
                      return (
                        <Table.Tr key={r.guid}>
                          <Table.Td>
                            <Text size="sm" style={{ wordBreak: 'break-word' }}>
                              {infoUrl ? (
                                <a href={infoUrl} target="_blank" rel="noreferrer">
                                  {title}
                                </a>
                              ) : (
                                title
                              )}
                            </Text>
                            {spanText && (
                              <Text size="xs" c="var(--ink-3)">
                                {spanText}
                              </Text>
                            )}
                          </Table.Td>
                          <Table.Td>
                            <Text size="sm" c="var(--ink-2)">
                              {indexer}
                            </Text>
                          </Table.Td>
                          <Table.Td>
                            <Text size="sm" className="release-search-size">
                              {formatBytes(size)}
                            </Text>
                          </Table.Td>
                          <Table.Td>
                            <div className="release-search-pills">
                              {direct ? (
                                <Tooltip label={t`Maki downloads it from the source itself, without seeders.`} maw={260}>
                                  <Text size="sm" component="span" c="var(--ink-2)" tabIndex={0}>
                                    <Trans>Direct</Trans>
                                  </Text>
                                </Tooltip>
                              ) : (
                                <Text
                                  size="sm"
                                  component="span"
                                  className="release-search-seeds"
                                  data-health={seedHealth(seeders, belowMinimum)}
                                >
                                  <IconArrowUp size={16} aria-hidden />
                                  {seeders ?? '?'}
                                </Text>
                              )}
                              {belowMinimum && (
                                <Tooltip
                                  maw={260}
                                  label={
                                    <Trans>
                                      Fewer than {minSeeders} seeders, so Maki won't grab it on its own. You can still
                                      grab it here.
                                    </Trans>
                                  }
                                >
                                  <Badge size="sm" variant="light" color="var(--warn)" tabIndex={0}>
                                    <Trans>Under minimum</Trans>
                                  </Badge>
                                </Tooltip>
                              )}
                            </div>
                          </Table.Td>
                          <Table.Td>
                            {parsed && verdictKey && (
                              <Tooltip
                                maw={320}
                                label={
                                  <Stack gap={2}>
                                    <Text size="xs">{proposalCountsText(parsed)}</Text>
                                    {parsed.reasons.map((code) => (
                                      <Text key={code} size="xs">
                                        {proposalReasonLabel(renderLabel, code)}
                                      </Text>
                                    ))}
                                    {relatedTitle && (
                                      <Text size="xs" c="var(--ink-3)">
                                        {t`Related series: ${relatedTitle}`}
                                      </Text>
                                    )}
                                  </Stack>
                                }
                              >
                                <div className="release-search-pills">
                                  <Badge size="sm" variant="light" color={QUALITY_TIER_COLOR[parsed.tier]}>
                                    {renderLabel(QUALITY_TIER_LABELS[parsed.tier])}
                                  </Badge>
                                  <Badge size="sm" variant="light" color={SPAN_VERDICT_COLOR[verdictKey]}>
                                    {renderLabel(SPAN_VERDICT_LABELS[verdictKey])}
                                  </Badge>
                                </div>
                              </Tooltip>
                            )}
                          </Table.Td>
                          <Table.Td ta="right">
                            <Button
                              size="compact-sm"
                              variant="subtle"
                              loading={grab.isPending && grab.variables?.release.guid === r.guid}
                              disabled={grab.isPending}
                              onClick={() =>
                                grab.mutate(
                                  { seriesId, release },
                                  {
                                    onSuccess: () => {
                                      notifications.show({
                                        message: direct
                                          ? now`Added to the queue: ${title}`
                                          : now`Sent to the download client: ${title}`,
                                        color: 'var(--ok)',
                                      })
                                      onClose()
                                    },
                                  },
                                )
                              }
                            >
                              <Trans>Grab</Trans>
                            </Button>
                          </Table.Td>
                        </Table.Tr>
                      )
                    })}
                  </Table.Tbody>
                </Table>
              </Table.ScrollContainer>
            </Panel>
          )}
        </Stack>
      )}

      <ModalFooter
        status={
          isFetching ? (
            <Trans>Searching…</Trans>
          ) : resultCount > 0 ? (
            <Trans>
              <Plural value={resultCount} one="# result" other="# results" /> from{' '}
              <Plural value={sourceCount} one="# source" other="# sources" />
            </Trans>
          ) : null
        }
      >
        <Button variant="default" onClick={onClose}>
          <Trans>Close</Trans>
        </Button>
      </ModalFooter>
    </Modal>
  )
}
