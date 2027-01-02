import { useCallback, useDeferredValue, useEffect, useRef, useState } from 'react'
import { useMediaQuery } from '@mantine/hooks'
import { ActionIcon, Badge, Button, Checkbox, Group, Skeleton, Table, Text, VisuallyHidden } from '@mantine/core'
import {
  IconFileTypePdf,
  IconFileUnknown,
  IconFileZip,
  IconBookmarks,
  IconFolder,
  IconLink,
  IconLock,
  IconLockOpen,
  IconRefresh,
  IconWand,
  IconListCheck,
  IconTrash,
} from '../lib/icons'
import { notifications } from '../lib/toast'
import { useSeriesFiles, useSeriesFilesSummary, useDeleteSeriesFiles } from '../api/hooks'
import { isOfflineUnavailable } from '../api/client'
import { offersPermanentDelete } from '../api/recycleBin'
import { BinNote } from './BinNote'
import { PermanentDeleteFallback } from './PermanentDeleteFallback'
import { useSetFileTrusted } from '../api/upgrades'
import type { SeriesFileDto } from '../api/types'
import { formatBytes, serverChapterLabel } from '../format'
import { LazyRowMenu } from './series/ChapterTableRows'
import { FileQualityBadge } from './series/FileQualityBadge'
import { useFileTableWindow } from './series/useFileTableWindow'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import { useLabel } from '../i18n-context'
import { isPdfFile } from '../lib/files'
import { addShown, allShownPicked, dropGone, removeShown } from '../lib/selection'
import { fileStatusVisual } from './ui/status'
import { Menu } from './ui/Menu'
import { MonoValue, sharedPrefixLength, splitForTruncation, textWidthCh } from './ui/MonoValue'
import { Callout } from './ui/Callout'
import { Panel } from './ui/Panel'
import { useAuth } from '../auth/AuthProvider'
import { LinkFileToChaptersModal } from './LinkFileToChaptersModal'
import { MarkChaptersModal, type MarkedFile } from './MarkChaptersModal'
import { RelinkFilesModal } from './RelinkFilesModal'
import { SectionHeader } from './ui/SectionHeader'
import { SelectionBar } from './ui/SelectionBar'
import { EmptyState } from './ui/EmptyState'
import { ListError } from './ui/ListState'
import { ConfirmDialog } from './ui/ConfirmDialog'
import { Tooltip } from './ui/Tooltip'

/** ["1", ..., "8", "8.5", "10"] → "1–8, 8.5, 10": whole-number runs collapse, so a long list never cuts mid-number. */
export function chapterRuns(numbers: string[]): string {
  const parts: string[] = []
  let start: string | null = null
  let prev: string | null = null
  const close = () => {
    if (start === null || prev === null) return
    parts.push(start === prev ? start : `${start}–${prev}`)
  }
  for (const n of numbers) {
    const value = Number(n)
    const follows = prev !== null && Number.isInteger(value) && Number.isInteger(Number(prev)) && value === Number(prev) + 1
    if (!follows) {
      close()
      start = n
    }
    prev = n
  }
  close()
  return parts.join(', ')
}

/** "21" → "Ch. 21"; ["21","22","23","25"] → "Ch. 21–23, 25". */
function mappedLabel(file: SeriesFileDto): string {
  const { mappedChapters } = file
  if (mappedChapters.length === 0) {
    // A linked volume with no chapter numbers backs volume entries, which carry its own label.
    if (file.status !== 'linked') return '-'
    return file.isVolume && file.parsedLabel !== null ? serverChapterLabel(file.parsedLabel) : now`One-shot`
  }
  const chapters = chapterRuns(mappedChapters)
  return now`Ch. ${chapters}`
}

const comparable = (label: string) => label.replace(/\s/g, '').replace(/–/g, '-').toLowerCase()

/** What the file name says, in the house form, when that is not what the file is mapped to. */
export function parsedElsewhere(file: SeriesFileDto): string | null {
  if (file.parsedLabel === null) return null
  const parsed = serverChapterLabel(file.parsedLabel)
  return comparable(parsed) === comparable(mappedLabel(file)) ? null : parsed
}

const hasLinks = (file: SeriesFileDto) => file.mappedChapters.length > 0 || file.status === 'linked'
/** A file whose chapters can start on different pages, and that Maki has a record of to keep them in. */
const hasSeveralChapters = (file: SeriesFileDto) => file.quality !== null && file.mappedChapters.length > 1
const MAPPED_TOOLTIP_EVENTS = { hover: true, focus: true, touch: true }
// The fixed columns take 784px; this leaves the file name about 190px before the table scrolls.
const FILE_TABLE_MIN_WIDTH = 974

export function SeriesFilesSection({ seriesId, onChangeFolder }: { seriesId: number; onChangeFolder?: () => void }) {
  const { t } = useLingui()
  const isPhone = useMediaQuery('(max-width: 47.99em)') ?? false
  const renderLabel = useLabel()
  const { can } = useAuth()
  const canLink = can('EditMetadata')
  const canDownload = can('DownloadChapters')
  const canDelete = can('DeleteSeries')
  const hasRowActions = canLink || canDownload || canDelete
  const [linkFile, setLinkFile] = useState<SeriesFileDto | null>(null)
  const [markFile, setMarkFile] = useState<MarkedFile | null>(null)
  const [relinkOpen, setRelinkOpen] = useState(false)
  const [selectMode, setSelectMode] = useState(false)
  const [selected, setSelected] = useState<Set<string>>(new Set())
  const [confirmOpen, setConfirmOpen] = useState(false)
  const [filesTbody, setFilesTbody] = useState<HTMLTableSectionElement | null>(null)
  const { data: fetchedFiles, isLoading, isFetching, refetch, error: filesError } = useSeriesFiles(seriesId)
  // The tab's count, already in from the page: Select takes its place before the listing lands.
  const { data: filesSummary } = useSeriesFilesSummary(seriesId)
  // Rows render in a deferred pass, like the chapter table's: a long folder took a second or two to
  // render, and the old tab stayed on screen until it had. The skeleton shows in the meantime. The
  // initial value is null, not undefined: React ignores an undefined one, so a cached listing would
  // render in the click's own pass again.
  const files = useDeferredValue(fetchedFiles ?? null, null)
  const canMark = canLink && (files?.some(hasSeveralChapters) ?? false)
  const rendering = isLoading || (fetchedFiles !== undefined && files === null)
  const deleteFiles = useDeleteSeriesFiles(seriesId)
  const [binRefused, setBinRefused] = useState(false)
  const closeConfirm = () => {
    setConfirmOpen(false)
    setBinRefused(false)
    // A row's own Delete selects just that file; cancelling leaves nothing selected.
    if (!selectMode) setSelected(new Set())
  }

  const deleteSelected = (permanent: boolean) =>
    deleteFiles.mutate(
      { relativePaths: [...selected], permanent },
      {
        onSuccess: (r) => {
          const done = permanent
            ? plural(r.deleted, { one: 'Deleted # file', other: 'Deleted # files' })
            : plural(r.deleted, { one: 'Moved # file to the recycle bin', other: 'Moved # files to the recycle bin' })
          notifications.show({
            color: r.failed > 0 ? 'var(--warn)' : 'var(--ok)',
            message:
              r.failed > 0
                ? `${done}, ${plural(r.failed, {
                    one: '# could not be moved (locked or permission denied)',
                    other: '# could not be moved (locked or permission denied)',
                  })}`
                : done,
          })
          closeConfirm()
          // What couldn't be deleted is still on disk, and stays picked.
          if (r.failed === 0 || !selectMode) exitSelectMode()
        },
        onError: (error) => {
          if (offersPermanentDelete(error)) setBinRefused(true)
        },
      },
    )
  const setFileTrusted = useSetFileTrusted()
  const picked = confirmOpen ? (files ?? []).filter((f) => selected.has(f.relativePath)) : []
  const pickedBytes = picked.reduce((sum, f) => (f.onDisk ? sum + f.size : sum), 0)
  const pickedSize = pickedBytes > 0 ? formatBytes(pickedBytes) : null

  const problems = files?.filter((f) => f.status !== 'linked').length ?? 0
  const unlinkedOnDisk = files?.filter((f) => f.onDisk && f.status !== 'linked').length ?? 0
  const missingCount = files?.filter((f) => f.status === 'missing').length ?? 0
  const fileCount = files?.length ?? 0
  const sharedPrefix = sharedPrefixLength((files ?? []).map((f) => f.fileName))
  const fileNameTailCh = Math.max(
    0,
    ...(files ?? []).map((f) =>
      textWidthCh(sharedPrefix ? f.fileName.slice(sharedPrefix) : splitForTruncation(f.fileName)[1]),
    ),
  )
  // When most of the folder is gone it is one problem, not twenty: one banner says so.
  const mostlyMissing = missingCount >= 2 && missingCount >= fileCount * 0.8

  const exitSelectMode = () => {
    setSelectMode(false)
    setSelected(new Set())
  }
  const selectButton = useRef<HTMLButtonElement>(null)
  const restoreSelectFocus = useRef(false)
  const closeSelection = useCallback((restoreFocus: boolean) => {
    restoreSelectFocus.current = restoreFocus
    setSelectMode(false)
    setSelected(new Set())
  }, [])
  useEffect(() => {
    if (selectMode || !restoreSelectFocus.current) return
    restoreSelectFocus.current = false
    selectButton.current?.focus({ preventScroll: true })
  }, [selectMode])

  // Only what is on disk can be picked, so a file that left it is no pick any more.
  const pathsOnDisk = (files ?? []).filter((f) => f.onDisk).map((f) => f.relativePath)
  const allPicked = allShownPicked(selected, pathsOnDisk)
  useEffect(() => {
    if (!fetchedFiles) return
    const onDisk = new Set(fetchedFiles.filter((f) => f.onDisk).map((f) => f.relativePath))
    setSelected((s) => dropGone(s, onDisk))
  }, [fetchedFiles])

  const toggleSelected = (path: string) =>
    setSelected((s) => {
      const next = new Set(s)
      if (next.has(path)) next.delete(path)
      else next.add(path)
      return next
    })

  const tableWindow = useFileTableWindow(
    files ?? [],
    filesTbody,
    `${seriesId}|${selectMode ? 'select' : 'view'}`,
  )
  const visibleFiles = files ? files.slice(tableWindow.start, tableWindow.end) : []
  const fileColumnCount = 5 + (selectMode ? 1 : hasRowActions ? 1 : 0)

  const renderTableHead = (rowIndexed: boolean) => (
    <Table.Thead>
      <Table.Tr aria-rowindex={rowIndexed ? 1 : undefined}>
        {selectMode && <Table.Th w={40}><VisuallyHidden><Trans>Select</Trans></VisuallyHidden></Table.Th>}
        <Table.Th><Trans>File</Trans></Table.Th>
        <Table.Th w={156}><Trans>Status</Trans></Table.Th>
        <Table.Th w={{ base: 152, lg: 252 }}><Trans>Mapped to</Trans></Table.Th>
        <Table.Th w={84}><Trans>Size</Trans></Table.Th>
        <Table.Th w={172}><Trans>Quality</Trans></Table.Th>
        {!selectMode && hasRowActions && <Table.Th w={18 + (canDelete ? 34 : 0) + (canLink ? 34 : 0) + (canMark ? 34 : 0) + (canDownload ? 34 : 0)}><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>}
      </Table.Tr>
    </Table.Thead>
  )

  // While the missing-files banner shows, its button is the one place Relink lives.
  const showRelink = !!files && files.length > 0 && !selectMode && canLink && !mostlyMissing
  // Delete is the one thing a selection can do.
  const showSelect = canDelete && (files ? files.some((f) => f.onDisk) : (filesSummary?.count ?? 0) > 0) && !selectMode
  const relinkTip = t`Rebuild chapter links from the folder, volumes first`

  return (
    <div>
      <SectionHeader
        icon={IconFolder}
        title={t`Files`}
        count={files?.length}
        action={
          isPhone ? (
            // Icons on a phone, as the Chapters tab does, so the actions stay on the title row.
            <Group gap="xs" wrap="nowrap">
              <ActionIcon
                size="input-xs"
                variant="default"
                aria-label={t`Refresh`}
                data-tip={t`Refresh`}
                loading={isFetching && !rendering}
                onClick={() => void refetch()}
              >
                <IconRefresh size={16} />
              </ActionIcon>
              {showRelink && (
                <ActionIcon
                  size="input-xs"
                  variant="default"
                  aria-label={t`Relink files`}
                  data-tip={relinkTip}
                  onClick={() => setRelinkOpen(true)}
                >
                  <IconWand size={16} />
                </ActionIcon>
              )}
              {showSelect && (
                <ActionIcon
                  ref={selectButton}
                  size="input-xs"
                  variant="default"
                  aria-label={t`Select`}
                  data-tip={t`Select`}
                  disabled={!files}
                  onClick={() => setSelectMode(true)}
                >
                  <IconListCheck size={16} />
                </ActionIcon>
              )}
            </Group>
          ) : (
            <Group gap="xs">
              <Button
                size="xs"
                variant="default"
                leftSection={<IconRefresh size={16} />}
                loading={isFetching && !rendering}
                onClick={() => void refetch()}
              >
                <Trans>Refresh</Trans>
              </Button>
              {showRelink && (
                <Button
                  size="xs"
                  variant="default"
                  leftSection={<IconWand size={16} />}
                  data-tip={relinkTip}
                  onClick={() => setRelinkOpen(true)}
                >
                  <Trans>Relink files</Trans>
                </Button>
              )}
              {showSelect && (
                <Button
                  ref={selectButton}
                  size="xs"
                  variant="default"
                  leftSection={<IconListCheck size={16} />}
                  disabled={!files}
                  onClick={() => setSelectMode(true)}
                >
                  <Trans>Select</Trans>
                </Button>
              )}
            </Group>
          )
        }
      />
      {/* Hidden only while the missing-files banner shows and accounts for every problem counted here. */}
      {files && problems > 0 && !(mostlyMissing && problems === missingCount) && (
        <Text size="sm" c="var(--ink-3)">
          <Plural value={problems} one="# needs attention" other="# need attention" />
        </Text>
      )}

      {(rendering ? (
          <Panel p={0} className="table-panel" mt="sm">
            <VisuallyHidden role="status">
              <Trans>Scanning folder…</Trans>
            </VisuallyHidden>
            <Table.ScrollContainer minWidth={FILE_TABLE_MIN_WIDTH}>
              <Table className="panel-table ops-table" layout="fixed" aria-busy>
                {renderTableHead(false)}
                <Table.Tbody>
                  <FileRowSkeletons actions={hasRowActions} />
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          </Panel>
        ) : !files && isOfflineUnavailable(filesError) ? (
          <EmptyState compact framed title={t`Not available offline`} />
        ) : !files && filesError ? (
          <ListError title={t`Couldn't load the series folder`} error={filesError} onRetry={refetch} />
        ) : !files || files.length === 0 ? (
          <EmptyState compact framed mood="asleep" title={t`No files in the series folder.`} />
        ) : (
        <>
          {mostlyMissing && (
            <Callout
              icon={IconFileUnknown}
              role="status"
              style={{ marginTop: 'var(--mantine-spacing-sm)' }}
              actions={
                canLink && (
                  <Button
                    size="xs"
                    variant="default"
                    leftSection={<IconWand size={16} />}
                    onClick={() => setRelinkOpen(true)}
                  >
                    <Trans>Relink files</Trans>
                  </Button>
                )
              }
            >
              <Text size="sm" c="var(--ink-2)">
                {missingCount === fileCount ? (
                  <Plural
                    value={missingCount}
                    one="The file listed for this series is missing from disk."
                    other="All # files listed for this series are missing from disk."
                  />
                ) : (
                  <Plural
                    value={fileCount}
                    one={`${missingCount} of # file listed for this series is missing from disk.`}
                    other={`${missingCount} of # files listed for this series are missing from disk.`}
                  />
                )}{' '}
                {canLink && (
                  <Trans>If they are in the folder under other names, Relink files finds them.</Trans>
                )}
              </Text>
            </Callout>
          )}
          {unlinkedOnDisk > 0 && canLink && (
            <Callout icon={IconLink} style={{ marginTop: 'var(--mantine-spacing-sm)' }}>
              <Text size="sm" c="var(--ink-2)">
                <Plural
                  value={unlinkedOnDisk}
                  one="# file in this folder isn't linked to any chapter, so it can't be read yet."
                  other="# files in this folder aren't linked to any chapter, so they can't be read yet."
                />{' '}
                <Trans>
                  That happens with omnibus volumes and names the matcher can't parse. Try Relink files
                  first, which reads each volume to find the chapters inside it; use the link button on
                  a row for anything it can't place.
                </Trans>
              </Text>
            </Callout>
          )}
          <Panel p={0} className="table-panel series-files-panel" mt="sm">
            <Table.ScrollContainer minWidth={FILE_TABLE_MIN_WIDTH}>
              {/* Fixed, so the file name takes what the other columns leave and loses its middle
                  rather than pushing them into wrapping. */}
              <Table
                className="panel-table ops-table series-files-table"
                layout="fixed"
                highlightOnHover
                aria-rowcount={files.length + 1}
              >
                {renderTableHead(true)}
                <Table.Tbody ref={setFilesTbody}>
                  {tableWindow.padTop > 0 && (
                    <tr
                      key="file-virtual-pad-top"
                      className="chapter-virtual-spacer"
                      aria-hidden
                      style={{ height: tableWindow.padTop }}
                    >
                      <td colSpan={fileColumnCount} />
                    </tr>
                  )}
                  {visibleFiles.map((f, offset) => {
                    const rowIndex = tableWindow.start + offset
                    const v = fileStatusVisual(f.status)
                    const { fileName } = f
                    const parsed = parsedElsewhere(f)
                    const parsedNote = parsed !== null && t`The file name says ${parsed}.`
                    return (
                      <Table.Tr
                        key={f.relativePath}
                        aria-rowindex={rowIndex + 2}
                        data-file-idx={rowIndex}
                        data-muted={f.status === 'missing' || undefined}
                      >
                        {selectMode && (
                          <Table.Td className="files-cell-select">
                            <Checkbox
                              checked={selected.has(f.relativePath)}
                              onChange={() => toggleSelected(f.relativePath)}
                              disabled={!f.onDisk}
                              aria-label={t`Select ${fileName}`}
                            />
                          </Table.Td>
                        )}
                        <Table.Td className="files-cell-name">
                          <Group gap={6} wrap="nowrap">
                            {isPdfFile(f.fileName) ? (
                              <IconFileTypePdf size={16} style={{ flexShrink: 0 }} />
                            ) : (
                              <IconFileZip size={16} style={{ flexShrink: 0 }} />
                            )}
                            <MonoValue
                              value={f.fileName}
                              full={f.relativePath}
                              splitAt={sharedPrefix || undefined}
                              tailCh={fileNameTailCh}
                              copy
                            />
                          </Group>
                        </Table.Td>
                        <Table.Td className="files-cell-status">
                          <Badge size="sm" variant="light" color={v.color} leftSection={<v.Icon size={12} />}>
                            {renderLabel(v.label)}
                          </Badge>
                        </Table.Td>
                        <Table.Td className="files-cell-mapped">
                          {f.isVolume && f.mappedChapters.length > 0 ? (
                            <Tooltip
                              label={
                                <>
                                  {plural(f.mappedChapters.length, {
                                    one: 'Volume file backing # chapter',
                                    other: 'Volume file backing # chapters',
                                  })}
                                  <br />
                                  {mappedLabel(f)}
                                  {parsedNote && (
                                    <>
                                      <br />
                                      {parsedNote}
                                    </>
                                  )}
                                </>
                              }
                              maw={360}
                              events={MAPPED_TOOLTIP_EVENTS}
                            >
                              <Text size="sm" className="mapped-to-label" truncate="end" tabIndex={0}>
                                {mappedLabel(f)}
                              </Text>
                            </Tooltip>
                          ) : !hasLinks(f) && f.onDisk && canLink && !selectMode ? (
                            <Tooltip label={parsedNote} disabled={!parsedNote}>
                              <Button
                                size="compact-xs"
                                variant="light"
                                leftSection={<IconLink size={13} />}
                                onClick={() => setLinkFile(f)}
                              >
                                <Trans>Link chapters</Trans>
                              </Button>
                            </Tooltip>
                          ) : hasLinks(f) ? (
                            <Tooltip
                              label={
                                parsedNote ? (
                                  <>
                                    {mappedLabel(f)}
                                    <br />
                                    {parsedNote}
                                  </>
                                ) : (
                                  mappedLabel(f)
                                )
                              }
                              maw={360}
                              events={MAPPED_TOOLTIP_EVENTS}
                            >
                              <Text size="sm" className="mapped-to-label" truncate="end" tabIndex={0}>
                                {mappedLabel(f)}
                              </Text>
                            </Tooltip>
                          ) : (
                            <Tooltip label={parsedNote} disabled={!parsedNote} events={MAPPED_TOOLTIP_EVENTS}>
                              <Text
                                size="sm"
                                c="var(--ink-3)"
                                truncate="end"
                                tabIndex={parsedNote ? 0 : undefined}
                              >
                                {mappedLabel(f)}
                              </Text>
                            </Tooltip>
                          )}
                        </Table.Td>
                        <Table.Td className="files-cell-size">
                          <Text size="sm" c="var(--ink-3)" style={{ whiteSpace: 'nowrap' }}>
                            {formatBytes(f.size)}
                          </Text>
                        </Table.Td>
                        <Table.Td className="files-cell-quality">
                          <FileQualityBadge quality={f.quality} />
                        </Table.Td>
                        {!selectMode && hasRowActions && (
                          <Table.Td className="files-cell-actions">
                            <Group gap={2} wrap="nowrap" justify="flex-end">
                            {/* An unlinked file has its Link chapters button under Mapped to. */}
                            {canLink && hasLinks(f) && (
                              <Tooltip label={t`Change linked chapters`}>
                                <ActionIcon
                                  variant="subtle"
                                  color="var(--neutral)"
                                  data-row-action=""
                                  disabled={!f.onDisk}
                                  onClick={() => setLinkFile(f)}
                                  aria-label={t`Change linked chapters of ${fileName}`}
                                >
                                  <IconLink size={19} />
                                </ActionIcon>
                              </Tooltip>
                            )}
                            {canLink && hasSeveralChapters(f) && (
                              <Tooltip label={t`Mark chapters`}>
                                <ActionIcon
                                  variant="subtle"
                                  color="var(--neutral)"
                                  data-row-action=""
                                  disabled={!f.onDisk}
                                  onClick={() => setMarkFile({ fileId: f.quality!.fileId, fileName })}
                                  aria-label={t`Mark where the chapters of ${fileName} start`}
                                >
                                  <IconBookmarks size={19} />
                                </ActionIcon>
                              </Tooltip>
                            )}
                            {canDownload && f.quality && (
                              <Tooltip
                                label={f.quality.trusted ? t`Allow upgrades` : t`Protect from upgrades`}
                              >
                                <ActionIcon
                                  variant="subtle"
                                  color="var(--neutral)"
                                  data-row-action=""
                                  onClick={() =>
                                    setFileTrusted.mutate({
                                      fileId: f.quality!.fileId,
                                      trusted: !f.quality!.trusted,
                                    })
                                  }
                                  aria-label={
                                    f.quality.trusted
                                      ? t`Allow upgrades to ${fileName}`
                                      : t`Protect ${fileName} from upgrades`
                                  }
                                >
                                  {f.quality.trusted ? <IconLockOpen size={19} /> : <IconLock size={19} />}
                                </ActionIcon>
                              </Tooltip>
                            )}
                            {canDelete && (
                              <LazyRowMenu
                                ariaLabel={t`More actions for ${fileName}`}
                                sheetTitle={fileName}
                                renderDropdown={() => (
                                  <Menu.Item
                                    color="var(--danger)"
                                    leftSection={<IconTrash size={16} />}
                                    disabled={!f.onDisk}
                                    onClick={() => {
                                      setSelected(new Set([f.relativePath]))
                                      setConfirmOpen(true)
                                    }}
                                  >
                                    <Trans>Delete file</Trans>
                                  </Menu.Item>
                                )}
                              />
                            )}
                            </Group>
                          </Table.Td>
                        )}
                      </Table.Tr>
                    )
                  })}
                  {tableWindow.padBottom > 0 && (
                    <tr
                      key="file-virtual-pad-bottom"
                      className="chapter-virtual-spacer"
                      aria-hidden
                      style={{ height: tableWindow.padBottom }}
                    >
                      <td colSpan={fileColumnCount} />
                    </tr>
                  )}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          </Panel>

          <SelectionBar
            open={selectMode}
            label={t`Selected files`}
            count={selected.size}
            all={{
              label: plural(pathsOnDisk.length, { one: 'All # on disk', other: 'All # on disk' }),
              pressed: allPicked,
              onToggle: () => setSelected((s) => (allPicked ? removeShown(s, pathsOnDisk) : addShown(s, pathsOnDisk))),
            }}
            actions={[]}
            danger={[
              {
                key: 'delete',
                label: t`Delete`,
                icon: IconTrash,
                onRun: () => setConfirmOpen(true),
                loading: deleteFiles.isPending,
              },
            ]}
            busy={deleteFiles.isPending}
            onClose={closeSelection}
          />

          <ConfirmDialog
            opened={confirmOpen}
            onClose={closeConfirm}
            title={t`Delete files?`}
            confirmLabel={<Trans>Delete files</Trans>}
            onConfirm={() => deleteSelected(false)}
            loading={deleteFiles.isPending}
            confirmDisabled={binRefused}
            items={[
              {
                effect: 'goes',
                label: pickedSize ? (
                  <Plural value={selected.size} one={`# file, ${pickedSize}`} other={`# files, ${pickedSize}`} />
                ) : (
                  <Plural value={selected.size} one="# file" other="# files" />
                ),
                note: <BinNote refused={binRefused} one={selected.size === 1} />,
              },
              ...(picked.some((f) => f.mappedChapters.length > 1)
                ? [{ effect: 'goes' as const, label: <Trans>Chapters in the same volume file lose it too</Trans> }]
                : []),
              {
                effect: 'stays',
                label: <Trans>The chapters and their reading history</Trans>,
                note: <Trans>Maki won't download them again unless you ask.</Trans>,
              },
            ]}
          >
            {binRefused && (
              <PermanentDeleteFallback loading={deleteFiles.isPending} onConfirm={() => deleteSelected(true)} />
            )}
          </ConfirmDialog>
        </>
      ))}

      <LinkFileToChaptersModal seriesId={seriesId} file={linkFile} onClose={() => setLinkFile(null)} />
      <MarkChaptersModal file={markFile} onClose={() => setMarkFile(null)} />
      <RelinkFilesModal
        seriesId={seriesId}
        opened={relinkOpen}
        onClose={() => setRelinkOpen(false)}
        onChangeFolder={
          onChangeFolder &&
          (() => {
            setRelinkOpen(false)
            onChangeFolder()
          })
        }
      />
    </div>
  )
}

const SKELETON_NAME_WIDTHS = ['72%', '58%', '66%', '50%', '62%', '54%']

/** Stand-in rows while the folder is scanned, one bar per real cell so the columns keep their widths. */
function FileRowSkeletons({ actions }: { actions: boolean }) {
  return SKELETON_NAME_WIDTHS.map((nameWidth, i) => (
    <Table.Tr key={i} aria-hidden>
      <Table.Td>
        <Group gap={6} wrap="nowrap">
          <Skeleton h={15} w={15} radius="xs" />
          <Skeleton h={14} w={nameWidth} />
        </Group>
      </Table.Td>
      <Table.Td><Skeleton h={18} w={78} radius="sm" /></Table.Td>
      <Table.Td><Skeleton h={14} w={120} /></Table.Td>
      <Table.Td><Skeleton h={14} w={52} /></Table.Td>
      <Table.Td><Skeleton h={18} w={110} radius="sm" /></Table.Td>
      {actions && <Table.Td><Skeleton h={18} w={56} ml="auto" /></Table.Td>}
    </Table.Tr>
  ))
}
