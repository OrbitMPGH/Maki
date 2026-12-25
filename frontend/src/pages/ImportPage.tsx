import { useRef, useState } from 'react'
import { ActionIcon, Button, Checkbox, Group, Modal, Progress, Select, Stack, Switch, Table, Tabs, Text, TextInput, VisuallyHidden } from '@mantine/core'
import {
  IconBan,
  IconEye,
  IconFolder,
  IconFolders,
  IconFolderSearch,
  IconPackageImport,
  IconSearch,
} from '../lib/icons'
import { notifications } from '../lib/toast'
import { FilterMenuButton } from '../components/ListControls'
import { useTabFade } from '../lib/useTabSwitch'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { msg, plural } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useSearchParams } from 'react-router-dom'
import { apiPost } from '../api/apiHelpers'
import { api } from '../api/client'
import { useAuth } from '../auth/AuthProvider'
import { useLibrarySettings, useMetadataSettings, useRootFolders } from '../api/hooks'
import {
  IMPORT_BATCH_SIZE,
  IMPORT_SKIP_REASONS,
  useIgnoreImportFolder,
  useIgnoredImportFolders,
  type ImportCandidateKind,
  type ImportRequestItem,
} from '../api/libraryImport'
import { useHubEvent } from '../api/signalr'
import { useLabel } from '../i18n-context'
import { randomUUID } from '../lib/uuid'
import type { MetadataSearchResult } from '../api/types'
import { IgnoredFoldersModal } from '../components/import/IgnoredFoldersModal'
import { ImportMatchFinder } from '../components/import/ImportMatchFinder'
import { ImportPlanModal } from '../components/import/ImportPlanModal'
import { ManualImport } from '../components/import/ManualImport'
import { MihonImport } from '../components/import/MihonImport'
import { RecentImports, UndoBatchButton } from '../components/import/RecentImports'
import { StepStrip, type Step } from '../components/ui/StepStrip'
import { ModalFooter, ModalHeading } from '../components/ui/ModalShell'
import { EmptyState } from '../components/ui/EmptyState'
import { TableSkeleton } from '../components/ui/TableSkeleton'
import { ListError } from '../components/ui/ListState'
import { PageHeader } from '../components/ui/PageHeader'
import { SectionHeader } from '../components/ui/SectionHeader'
import { Panel } from '../components/ui/Panel'
import { Thumb } from '../components/ui/Thumb'
import { LightBadge } from '../components/series/lightMantine'
import { okButtonVars } from '../components/ui/status'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { MODAL_SIZE } from '../components/ui/modalSizes'
import { Tooltip } from '../components/ui/Tooltip'

/**
 * Words the import stage keys the server sends (`Maki.Api.Services.ImportStage`). The broadcast
 * reaches every admin connection at once and they don't share a language, so the server sends a
 * machine key rather than prose and this is where it becomes words. Descriptors, not rendered
 * strings: this list is built once when the module loads, see {@link useIncognitoOptions} for why.
 */
const STAGE_LABELS: Record<string, MessageDescriptor> = {
  fetchingMetadata: msg`Fetching metadata`,
  renamingFolder: msg`Renaming folder`,
  mergingFolder: msg`Merging folder`,
  downloadingCover: msg`Downloading cover`,
  addingFiles: msg`Adding files`,
  updatingComicInfo: msg`Updating ComicInfo`,
  linkingFiles: msg`Linking files`,
  imported: msg`Imported`,
  failed: msg`Failed`,
}

interface ScanCandidate {
  folderName: string
  cleanedTitle: string
  comicCount: number
  recognizedCount: number
  matches: MetadataSearchResult[]
  /** Set when the folder belongs to a series already in the library that has no files yet. */
  existingSeriesId: number | null
  /** `restore` is an archived series' folder: importing puts the series back in the library. */
  kind: ImportCandidateKind
  /** What found the first match: `link`, `comicInfo`, `seriesJson`, `folder` or `library`. */
  matchSource?: string | null
  /** The ComicInfo or series.json name, or the web link, that found the first match. */
  matchHint?: string | null
  /** Comics directly in the root, gathered into `folderName` on import. */
  looseFiles?: string[] | null
  /** The title an import without a match starts from: the name the files carry, else the folder's. */
  localTitle?: string | null
}

/** The selection value for importing a folder without a match. MangaBaka ids are numbers, so it cannot clash. */
const LOCAL_MATCH = 'local'
const MAX_LOCAL_TITLE = 300

/** How the scan found a folder's first match, under the folder name. */
function MatchSourceNote({ candidate }: { candidate: ScanCandidate }) {
  const { cleanedTitle } = candidate
  const hint = candidate.matchHint ?? ''
  switch (candidate.matchSource) {
    case 'link':
      return (
        <Tooltip label={hint} disabled={!hint}>
          <Text size="xs" c="var(--ok)">
            <Trans>matched by a link in ComicInfo.xml</Trans>
          </Text>
        </Tooltip>
      )
    case 'comicInfo':
      return (
        <Text size="xs" c="var(--ink-3)">
          <Trans>searched as “{hint}” from ComicInfo.xml</Trans>
        </Text>
      )
    case 'seriesJson':
      return (
        <Text size="xs" c="var(--ink-3)">
          <Trans>searched as “{hint}” from series.json</Trans>
        </Text>
      )
    default:
      return (
        <Text size="xs" c="var(--ink-3)">
          <Trans>searched as “{cleanedTitle}”</Trans>
        </Text>
      )
  }
}

interface ImportResultDto {
  folderName: string
  success: boolean
  error: string | null
  seriesId: number | null
  newFolderName: string | null
  filesLinked: number
  filesUnrecognized: number
  warnings?: string[] | null
  skipped?: { name: string; reason: string }[] | null
  /** Files registered but not linked yet; the background source match links them. */
  filesAdded: number
  linkPending: boolean
}

/** `seriesFilesLinked` hub event: the background link stage finished one imported series. */
interface FilesLinkedEvent {
  seriesId: number
  linked: number
  total: number
}

interface ImportProgressEvent {
  folderName: string
  stage: string
  current: number | null
  total: number | null
  done: boolean
  success: boolean
  error: string | null
  /** The client-generated id of the import run this event belongs to; absent from older payloads. */
  operationId?: string | null
}

const MIHON_MODE = 'mihon'
const MANUAL_MODE = 'manual'

/**
 * The Mihon tab needs the local MangaBaka dump (matching reads it), so it follows the same gate
 * as Discover. The chosen tab lives in `?mode=` so a refresh keeps it.
 */
export default function ImportPage() {
  const { t } = useLingui()
  const { data: metadata } = useMetadataSettings()
  const [searchParams, setSearchParams] = useSearchParams()
  const mihonAvailable = Boolean(metadata?.dumpPresent)
  const mihonMode = mihonAvailable && searchParams.get('mode') === MIHON_MODE
  const manualMode = searchParams.get('mode') === MANUAL_MODE
  const tab = mihonMode ? MIHON_MODE : manualMode ? MANUAL_MODE : 'folders'
  const tabFade = useTabFade(tab)

  return (
    <SurfaceFrame className="import-surface" pageStyle="operational">
      <PageHeader
        compact
        title={t`Import`}
      />
      <Tabs
        value={tab}
        variant="unstyled"
        classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
        onChange={(v) => {
          const next = new URLSearchParams(searchParams)
          if (v === MIHON_MODE || v === MANUAL_MODE) next.set('mode', v)
          else next.delete('mode')
          next.delete('path')
          setSearchParams(next, { replace: true })
        }}
      >
        <Tabs.List>
          <Tabs.Tab value="folders">
            <Trans>Folders</Trans>
          </Tabs.Tab>
          <Tabs.Tab value={MANUAL_MODE}>
            <Trans>Manual import</Trans>
          </Tabs.Tab>
          {mihonAvailable && (
            <Tabs.Tab value={MIHON_MODE}>
              <Trans>Mihon backup</Trans>
            </Tabs.Tab>
          )}
        </Tabs.List>
      </Tabs>
      <div className="tab-panel-stage" {...tabFade}>
        {mihonMode ? (
          <MihonImport />
        ) : manualMode ? (
          <ManualImport key={searchParams.get('path') ?? ''} initialPath={searchParams.get('path')} />
        ) : (
          <FolderImport />
        )}
      </div>
    </SurfaceFrame>
  )
}

function FolderImport() {
  const { t } = useLingui()
  const label = useLabel()
  const { data: rootFolders } = useRootFolders()
  const { data: librarySettings } = useLibrarySettings()
  const [pickedRootId, setRootFolderId] = useState<string | null>(null)
  // The only root folder needs no picking.
  const rootFolderId = pickedRootId ?? (rootFolders?.length === 1 ? String(rootFolders[0].id) : null)
  const [candidates, setCandidates] = useState<ScanCandidate[] | null>(null)
  // The root folder `candidates` was scanned from, so switching the Select above can't send the
  // new root paired with folder names that were only ever scanned from the old one.
  const [scannedRootFolderId, setScannedRootFolderId] = useState<string | null>(null)
  const [selection, setSelection] = useState<Record<string, string>>({}) // folderName -> providerId ('' = skip)
  // Matches picked by hand (search or pasted id), shown ahead of the scan's own candidates.
  const [pickedMatches, setPickedMatches] = useState<Record<string, MetadataSearchResult[]>>({})
  // Titles typed for folders imported without a match.
  const [localTitles, setLocalTitles] = useState<Record<string, string>>({})
  const [finderFor, setFinderFor] = useState<ScanCandidate | null>(null)
  const [ignoredOpen, setIgnoredOpen] = useState(false)
  const [previewItems, setPreviewItems] = useState<ImportRequestItem[] | null>(null)
  // The run whose results are on screen, which is the batch its Undo button undoes.
  const [lastRunId, setLastRunId] = useState<string | null>(null)
  const queryClient = useQueryClient()
  const { can } = useAuth()
  const scannedRoot = scannedRootFolderId === null ? null : Number(scannedRootFolderId)
  const { data: ignoredFolders } = useIgnoredImportFolders(scannedRoot)
  const ignoreFolder = useIgnoreImportFolder()
  const [results, setResults] = useState<ImportResultDto[] | null>(null)
  const [progress, setProgress] = useState<Record<string, ImportProgressEvent>>({})
  // Keyed by series id. Recorded whatever import they belong to: a quick series can finish linking
  // before the batch that imported it has returned its results.
  const [linkedSeries, setLinkedSeries] = useState<Record<number, FilesLinkedEvent>>({})
  const [confirmOpen, setConfirmOpen] = useState(false)
  const [updateComicInfo, setUpdateComicInfo] = useState(true)
  const [showInLibrary, setShowInLibrary] = useState(false)
  // Read (not rendered) inside the hub handler below to drop events from a run this tab isn't
  // showing, e.g. another admin's import in progress at the same time.
  const operationIdRef = useRef<string | null>(null)
  const keepResultsRef = useRef(false)

  useHubEvent<ImportProgressEvent>('importProgress', (evt) => {
    if (evt.operationId != null && evt.operationId !== operationIdRef.current) return
    setProgress((p) => ({ ...p, [evt.folderName]: evt }))
  })

  useHubEvent<FilesLinkedEvent>('seriesFilesLinked', (evt) => {
    setLinkedSeries((l) => ({ ...l, [evt.seriesId]: evt }))
  })

  const clearScan = () => {
    setCandidates(null)
    setScannedRootFolderId(null)
    setResults(null)
    setSelection({})
    setPickedMatches({})
    setLocalTitles({})
    setProgress({})
    setLinkedSeries({})
  }

  const matchesOf = (c: ScanCandidate) => {
    const picked = pickedMatches[c.folderName] ?? []
    return [...picked, ...c.matches.filter((m) => !picked.some((p) => p.providerId === m.providerId))]
  }

  const ignore = (folderName: string) => {
    if (scannedRoot === null) return
    ignoreFolder.mutate(
      { rootFolderId: scannedRoot, folderName },
      {
        onSuccess: () => {
          setCandidates((list) => list?.filter((c) => c.folderName !== folderName) ?? null)
          setSelection((s) => ({ ...s, [folderName]: '' }))
        },
      },
    )
  }

  const pickMatch = (folderName: string, match: MetadataSearchResult) => {
    setPickedMatches((p) => ({
      ...p,
      [folderName]: [match, ...(p[folderName] ?? []).filter((m) => m.providerId !== match.providerId)],
    }))
    setSelection((s) => ({ ...s, [folderName]: match.providerId }))
    setFinderFor(null)
  }

  // Only the latest scan of the root still selected may fill the table: an older one landing after
  // the root was switched would pair the new root with the old root's folders.
  const selectedRootRef = useRef(rootFolderId)
  selectedRootRef.current = rootFolderId
  const latestScanRef = useRef(0)
  const scan = useMutation({
    mutationFn: (folderId: number) =>
      api<ScanCandidate[]>(`/libraryimport/scan?rootFolderId=${folderId}`),
    // A first scan that fails says so in place of the results; a rescan over results keeps the toast.
    meta: candidates ? undefined : { silent: true },
    onMutate: () => ++latestScanRef.current,
    onSuccess: (data, folderId, scanId) => {
      if (scanId !== latestScanRef.current || String(folderId) !== selectedRootRef.current) return
      setCandidates(data)
      setScannedRootFolderId(String(folderId))
      if (!keepResultsRef.current) setResults(null)
      keepResultsRef.current = false
      const initial: Record<string, string> = {}
      for (const c of data) {
        if (c.matches.length > 0 && c.existingSeriesId === null) {
          initial[c.folderName] = c.matches[0].providerId
        }
      }
      setSelection(initial)
    },
  })

  const doImport = useMutation({
    mutationFn: async (payload: {
      rootFolderId: number
      items: ImportRequestItem[]
      updateComicInfo: boolean
      operationId: string
    }) => {
      // The server caps a batch at IMPORT_BATCH_SIZE so one request can't run long enough to hit
      // a proxy timeout. Send sequentially: imports touch the same root folder, and per-row
      // progress arrives over SignalR regardless of how the batches are split.
      // Results are recorded as each batch lands, so a later batch failing outright (network
      // drop, server error) never discards the successes already reported.
      const results: ImportResultDto[] = []
      for (let i = 0; i < payload.items.length; i += IMPORT_BATCH_SIZE) {
        const batch = await apiPost<ImportResultDto[]>(
          '/libraryimport/import',
          { ...payload, items: payload.items.slice(i, i + IMPORT_BATCH_SIZE) },
        )
        results.push(...batch)
        setResults([...results])
      }
      return results
    },
    onMutate: (payload) => {
      operationIdRef.current = payload.operationId
      setLastRunId(payload.operationId)
      setResults(null)
      setLinkedSeries({})
      // Every selected row starts out queued; SignalR events overwrite per row.
      const queued: Record<string, ImportProgressEvent> = {}
      for (const item of payload.items) {
        queued[item.folderName] = {
          folderName: item.folderName,
          stage: 'Queued',
          current: null,
          total: null,
          done: false,
          success: false,
          error: null,
        }
      }
      setProgress(queued)
    },
    onSuccess: (data) => {
      const ok = data.filter((r) => r.success).length
      const total = data.length
      notifications.show({
        message: plural(total, {
          one: `Imported ${ok}/# folder`,
          other: `Imported ${ok}/# folders`,
        }),
        color: ok === data.length ? 'var(--ok)' : 'var(--warn)',
      })
      setProgress({})
      void queryClient.invalidateQueries({ queryKey: ['libraryimport', 'batches'] })
      if (rootFolderId) {
        keepResultsRef.current = true
        scan.mutate(Number(rootFolderId))
      }
    },
    // Results-so-far were already recorded batch by batch above, and the error toast comes from the
    // global handler in main.tsx. The rescan drops the folders the earlier batches imported, so
    // trying again does not send them a second time.
    onError: () => {
      setProgress({})
      void queryClient.invalidateQueries({ queryKey: ['libraryimport', 'batches'] })
      if (rootFolderId) {
        keepResultsRef.current = true
        scan.mutate(Number(rootFolderId))
      }
    },
  })

  const afterUndo = () => {
    setResults(null)
    setLinkedSeries({})
    if (scannedRootFolderId) scan.mutate(Number(scannedRootFolderId))
  }
  const importedCount = (results ?? []).filter((r) => r.success).length

  const linkingIds = (results ?? []).filter((r) => r.linkPending && r.seriesId !== null).map((r) => r.seriesId!)
  const linkingTotal = linkingIds.length
  const linkingDone = linkingIds.filter((id) => linkedSeries[id] !== undefined).length

  // An archived series is out of the library, so its folder is shown like a new one.
  const inLibrary = (c: ScanCandidate) => c.existingSeriesId !== null && c.kind !== 'restore'
  const inLibraryCount = candidates?.filter(inLibrary).length ?? 0
  const visibleCandidates = candidates?.filter((c) => showInLibrary || !inLibrary(c)) ?? null
  const visibleFolders = new Set(visibleCandidates?.map((c) => c.folderName))
  const localTitleOf = (c: ScanCandidate) => localTitles[c.folderName] ?? c.localTitle ?? c.cleanedTitle
  const itemFor = (c: ScanCandidate, selected: string): ImportRequestItem =>
    selected === LOCAL_MATCH
      ? {
          folderName: c.folderName,
          metadataProviderId: '',
          localTitle: localTitleOf(c).trim(),
          looseFiles: c.looseFiles ?? null,
        }
      : { folderName: c.folderName, metadataProviderId: selected, looseFiles: c.looseFiles ?? null }
  // A hidden row never imports, even if it was ticked while the toggle was on.
  const selectedItems: ImportRequestItem[] = (candidates ?? [])
    .filter((c) => visibleFolders.has(c.folderName) && (selection[c.folderName] ?? '') !== '')
    .filter((c) => selection[c.folderName] !== LOCAL_MATCH || localTitleOf(c).trim() !== '')
    .map((c) => itemFor(c, selection[c.folderName]))
  const selectedCount = selectedItems.length
  const restoresOnly =
    selectedCount > 0 &&
    selectedItems.every((i) => candidates?.find((c) => c.folderName === i.folderName)?.kind === 'restore')

  const importing = Object.keys(progress).length > 0 || doImport.isPending
  const rootPath = rootFolders?.find((f) => String(f.id) === rootFolderId)?.path
  const steps: Step[] = [
    {
      label: t`Scan`,
      hint: rootPath ?? t`Pick a root folder and scan it`,
      state: candidates === null ? 'current' : 'done',
    },
    {
      label: t`Review`,
      hint:
        candidates === null
          ? t`Confirm metadata matches`
          : plural(selectedCount, { one: '# folder selected', other: '# folders selected' }),
      state: candidates === null ? 'todo' : importing ? 'done' : 'current',
    },
    {
      label: t`Import`,
      hint: importing
        ? t`Importing…`
        : results && results.length > 0
          ? plural(importedCount, { one: '# imported', other: '# imported' })
          : t`Link files and report results`,
      state: importing ? 'current' : results && results.length > 0 ? 'done' : 'todo',
    },
  ]


  return (
    <Stack gap="xl">
      <Panel p="sm" className="import-toolbar">
        <StepStrip steps={steps} label={t`Import progress`} />
        <Group gap="sm" wrap="wrap">
          <FilterMenuButton
            className="import-root-select"
            icon={IconFolder}
            label={t`Root folder`}
            options={rootFolders?.map((f) => ({ value: String(f.id), label: f.path })) ?? []}
            disabled={doImport.isPending}
            value={rootFolderId}
            onChange={(v) => {
              setRootFolderId(v)
              // Candidates (and any selection/results/progress built on them) were scanned from
              // scannedRootFolderId; switching roots must not let Import send this new root
              // paired with folder names that only exist under the old one.
              if (v !== scannedRootFolderId) clearScan()
            }}
          />
          {/* data-disabled while no root is picked, so the tooltip saying why can still show. */}
          <Tooltip label={t`Choose a root folder first`} disabled={!!rootFolderId} events={{ hover: true, focus: true, touch: true }}>
            <Button
              variant={candidates && candidates.length > 0 ? 'default' : 'filled'}
              leftSection={<IconFolderSearch size={16} />}
              onClick={() => rootFolderId && scan.mutate(Number(rootFolderId))}
              loading={scan.isPending}
              data-disabled={!rootFolderId || undefined}
              aria-disabled={!rootFolderId}
              disabled={doImport.isPending}
            >
              <Trans>Scan</Trans>
            </Button>
          </Tooltip>
          {candidates && candidates.length > 0 && (
            <Group gap="sm" ml="auto" className="import-toolbar-actions">
              <Button
                variant="default"
                leftSection={<IconEye size={16} />}
                disabled={selectedCount === 0 || doImport.isPending}
                onClick={() => setPreviewItems(selectedItems)}
              >
                <Plural value={selectedCount} one="Preview # selected" other="Preview # selected" />
              </Button>
              <Button
                color="var(--ok)"
                vars={okButtonVars}
                leftSection={<IconPackageImport size={16} />}
                loading={doImport.isPending}
                disabled={selectedCount === 0}
                onClick={() => {
                  // Reopen defaulting to the global "write ComicInfo" setting (still overridable here).
                  setUpdateComicInfo(librarySettings?.writeComicInfo ?? true)
                  setConfirmOpen(true)
                }}
              >
                {restoresOnly ? (
                  <Plural value={selectedCount} one="Restore # selected" other="Restore # selected" />
                ) : (
                  <Plural value={selectedCount} one="Import # selected" other="Import # selected" />
                )}
              </Button>
            </Group>
          )}
        </Group>
      </Panel>

      <Modal
        opened={confirmOpen}
        onClose={() => setConfirmOpen(false)}
        title={
          <ModalHeading
            title={
              restoresOnly ? (
                <Plural value={selectedCount} one="Restore # folder?" other="Restore # folders?" />
              ) : (
                <Plural value={selectedCount} one="Import # folder?" other="Import # folders?" />
              )
            }
            description={<Trans>Folders are renamed to the English title.</Trans>}
          />
        }
        size={MODAL_SIZE.default}
      >
        <Checkbox
          label={t`Standardize ComicInfo.xml inside the imported files (recommended)`}
          checked={updateComicInfo}
          onChange={(e) => setUpdateComicInfo(e.currentTarget.checked)}
          description={t`Helps Kavita group these files with later downloads.`}
        />
        <ModalFooter>
          <Button variant="default" onClick={() => setConfirmOpen(false)}>
            <Trans>Cancel</Trans>
          </Button>
          <Button
            color="var(--ok)"
            vars={okButtonVars}
            onClick={() => {
              setConfirmOpen(false)
              // rootFolderId must still be the root candidates were scanned from; the Select's
              // onChange already clears candidates on any other change, this is just the guard.
              if (rootFolderId && rootFolderId === scannedRootFolderId) {
                doImport.mutate({
                  rootFolderId: Number(rootFolderId),
                  items: selectedItems,
                  updateComicInfo,
                  operationId: randomUUID(),
                })
              }
            }}
          >
            {restoresOnly ? <Trans context="series">Restore</Trans> : <Trans>Import</Trans>}
          </Button>
        </ModalFooter>
      </Modal>

      {results && results.length > 0 && (
        <Panel p="md">
        <Stack className="import-results" gap={4}>
          {importedCount > 0 && lastRunId && !doImport.isPending && (
            <Group justify="flex-end">
              <UndoBatchButton batchId={lastRunId} count={importedCount} onUndone={afterUndo} />
            </Group>
          )}
          {linkingTotal > 0 && (
            <Text size="sm" c="var(--ink-2)" mb={4}>
              {linkingDone < linkingTotal ? (
                <Trans>
                  Finding sources and linking files in the background: {linkingDone} of {linkingTotal}{' '}
                  series done
                </Trans>
              ) : (
                <Plural
                  value={linkingTotal}
                  one="Sources found and files linked for # series"
                  other="Sources found and files linked for # series"
                />
              )}
            </Text>
          )}
          {results.map((r) => {
            const folderLabel = r.newFolderName ?? r.folderName
            const { filesLinked, filesUnrecognized, filesAdded } = r
            const skipped = r.skipped ?? []
            const skippedCount = skipped.length
            const linkedEvent = r.linkPending && r.seriesId !== null ? linkedSeries[r.seriesId] : undefined
            const linkedCount = linkedEvent?.linked ?? 0
            const linkTotal = linkedEvent?.total ?? 0
            const notLinked = linkTotal - linkedCount
            const tone = !r.success
              ? 'var(--danger)'
              : skippedCount > 0 || notLinked > 0
                ? 'var(--warn)'
                : r.linkPending && !linkedEvent
                  ? 'var(--ink-2)'
                  : 'var(--ok)'
            return (
              <Stack key={r.folderName} gap={0}>
                <Text c={tone} size="sm">
                  {r.success && r.linkPending ? (
                    linkedEvent ? (
                      <Trans>
                        {folderLabel}: linked {linkedCount} of{' '}
                        <Plural value={linkTotal} one="# file" other="# files" />
                      </Trans>
                    ) : (
                      <Trans>
                        {folderLabel}: added <Plural value={filesAdded} one="# file" other="# files" />, linking
                        once sources are found
                      </Trans>
                    )
                  ) : r.success ? (
                    skippedCount > 0 ? (
                      <Trans>
                        {folderLabel}: linked <Plural value={filesLinked} one="# file" other="# files" />,{' '}
                        <Plural value={skippedCount} one="# not linked" other="# not linked" />
                      </Trans>
                    ) : filesUnrecognized > 0 ? (
                      <Trans>
                        {folderLabel}: linked <Plural value={filesLinked} one="# file" other="# files" />,{' '}
                        <Plural value={filesUnrecognized} one="# unrecognized" other="# unrecognized" />
                      </Trans>
                    ) : (
                      <Trans>
                        {folderLabel}: linked <Plural value={filesLinked} one="# file" other="# files" />
                      </Trans>
                    )
                  ) : (
                    <>
                      {r.folderName}: {r.error}
                    </>
                  )}
                </Text>
                {skipped.map((f) => {
                  const { name } = f
                  const reason = label(IMPORT_SKIP_REASONS[f.reason] ?? f.reason)
                  return (
                    <Text key={name} size="xs" c="var(--ink-3)" pl="md">
                      <Trans>
                        {name}: {reason}
                      </Trans>
                    </Text>
                  )
                })}
                {(r.warnings ?? []).map((w) => (
                  <Text key={w} size="xs" c="var(--warn)" pl="md">
                    {w}
                  </Text>
                ))}
              </Stack>
            )
          })}
        </Stack>
        </Panel>
      )}

      {rootFolders && rootFolders.length === 0 ? (
        <EmptyState
          compact
          framed
          mood="asking"
          title={t`No root folders yet`}
          description={t`Scanning needs a root folder.`}
          actionLabel={t`Open settings`}
          actionTo="/settings?tab=library&s=root-folders"
        />
      ) : !visibleCandidates && scan.isPending ? (
        <div className="delayed-fallback" aria-busy>
          <TableSkeleton columns={4} />
        </div>
      ) : !visibleCandidates && scan.isError ? (
        <ListError
          title={t`Couldn't scan the folder`}
          error={scan.error}
          onRetry={() => scan.variables !== undefined && scan.mutate(scan.variables)}
        />
      ) : (
        !visibleCandidates && (
          <EmptyState
            compact
            framed
            mood="asking"
            title={rootFolderId ? t`Scan the root folder` : t`Choose a root folder`}
          />
        )
      )}

      {visibleCandidates && (
      <Stack gap="sm">
        <SectionHeader
          icon={IconFolders}
          title={t`Folders`}
          count={visibleCandidates.length}
          action={
            (ignoredFolders?.length ?? 0) > 0 || inLibraryCount > 0 ? (
              <Group gap="md" justify="flex-end">
                {(ignoredFolders?.length ?? 0) > 0 && (
                  <Button variant="subtle" size="xs" onClick={() => setIgnoredOpen(true)}>
                    <Plural
                      value={ignoredFolders?.length ?? 0}
                      one="# ignored folder"
                      other="# ignored folders"
                    />
                  </Button>
                )}
                {inLibraryCount > 0 && (
                  <Tooltip
                    label={t`Their folders have comics that are not linked yet. Importing links them into the existing series.`}
                    maw={280}
                  >
                    <Switch
                      size="xs"
                      checked={showInLibrary}
                      onChange={(e) => setShowInLibrary(e.currentTarget.checked)}
                      label={
                        <Plural
                          value={inLibraryCount}
                          one="Show # series already in the library"
                          other="Show # series already in the library"
                        />
                      }
                    />
                  </Tooltip>
                )}
              </Group>
            ) : undefined
          }
        />

      {visibleCandidates.length === 0 && (
        <EmptyState
          compact
          framed
          mood="asleep"
          title={t`Nothing to import`}
          description={t`Every folder in this root is already in the library, ignored, or holds no comics.`}
        />
      )}

      {visibleCandidates.length > 0 && (
        <Panel p={0} className="table-panel">
          <Table.ScrollContainer minWidth={720}>
            <Table className="panel-table ops-table import-table">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th w={40}><VisuallyHidden><Trans>Select</Trans></VisuallyHidden></Table.Th>
                  <Table.Th>
                    <Trans>Folder</Trans>
                  </Table.Th>
                  <Table.Th>
                    <Trans>Files</Trans>
                  </Table.Th>
                  <Table.Th w={420}>
                    <Trans>Match</Trans>
                  </Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {visibleCandidates.map((c) => {
                  const selected = selection[c.folderName] ?? ''
                  const local = selected === LOCAL_MATCH
                  // A folder a series already holds imports into that series, never as a second one.
                  const canImportLocal = c.existingSeriesId === null
                  const localTitle = localTitleOf(c)
                  const matches = matchesOf(c)
                  const match = matches.find((m) => m.providerId === selected)
                  const rowProgress = progress[c.folderName]
                  const { cleanedTitle, comicCount, recognizedCount, folderName } = c
                  const unrecognizedCount = comicCount - recognizedCount
                  const title = c.matches[0]?.title ?? cleanedTitle
                  const restoreLabel =
                    c.kind === 'restore' ? t({ message: `Restore ${title}`, context: 'series' }) : null
                  const restoreLocked = c.kind === 'restore' && !can('ArchiveSeries')
                  return (
                    <Table.Tr key={c.folderName}>
                      <Table.Td>
                        <Tooltip
                          label={t({
                            message: 'Restoring an archived series needs the Archive series permission',
                            context: 'series',
                          })}
                          disabled={!restoreLocked}
                          maw={240}
                        >
                          <span style={{ display: 'inline-flex' }}>
                            <Checkbox
                              aria-label={restoreLabel ?? t`Import ${folderName}`}
                              checked={selected !== ''}
                              disabled={
                                doImport.isPending || restoreLocked || (matches.length === 0 && !canImportLocal)
                              }
                              onChange={(e) => {
                                // Capture before setState: React nulls currentTarget after the handler.
                                const checked = e.currentTarget.checked
                                setSelection((s) => ({
                                  ...s,
                                  [c.folderName]: checked ? matches[0]?.providerId ?? (canImportLocal ? LOCAL_MATCH : '') : '',
                                }))
                              }}
                            />
                          </span>
                        </Tooltip>
                      </Table.Td>
                      <Table.Td>
                        <Group gap={4} wrap="nowrap" justify="space-between">
                          <Text size="sm" fw={600}>
                            {c.folderName}
                          </Text>
                          <Group gap={2} wrap="nowrap">
                            {selected !== '' && (
                              <ActionIcon
                                variant="subtle"
                                size="sm"
                                color="var(--ink-3)"
                                aria-label={t`Preview the import of ${folderName}`}
                                data-tip={t`Preview the import`}
                                onClick={() => setPreviewItems([itemFor(c, selected)])}
                                disabled={doImport.isPending || (local && localTitle.trim() === '')}
                              >
                                <IconEye size={16} />
                              </ActionIcon>
                            )}
                            {c.existingSeriesId === null && !c.looseFiles && (
                              <ActionIcon
                                variant="subtle"
                                size="sm"
                                color="var(--ink-3)"
                                aria-label={t`Ignore ${folderName}`}
                                data-tip={t`Ignore this folder`}
                                onClick={() => ignore(c.folderName)}
                                disabled={doImport.isPending || !!rowProgress}
                              >
                                <IconBan size={16} />
                              </ActionIcon>
                            )}
                          </Group>
                        </Group>
                        {c.looseFiles && (
                          <Tooltip label={c.looseFiles.join(', ')} maw={320}>
                            <Text size="xs" c="var(--ink-2)">
                              <Plural
                                value={c.looseFiles.length}
                                one="# loose file in the root, moved into this folder on import"
                                other="# loose files in the root, moved into this folder on import"
                              />
                            </Text>
                          </Tooltip>
                        )}
                        {restoreLabel ? (
                          <LightBadge color="var(--neutral)">
                            {restoreLabel}
                          </LightBadge>
                        ) : c.existingSeriesId !== null ? (
                          <LightBadge color="var(--ok)">
                            <Trans>In library</Trans>
                          </LightBadge>
                        ) : (
                          <MatchSourceNote candidate={c} />
                        )}
                      </Table.Td>
                      <Table.Td>
                        <Text size="sm">
                          <Plural value={comicCount} one="# comic" other="# comics" />
                        </Text>
                        {recognizedCount < comicCount && (
                          <LightBadge color="var(--warn)">
                            <Plural value={unrecognizedCount} one="# unrecognized" other="# unrecognized" />
                          </LightBadge>
                        )}
                      </Table.Td>
                      <Table.Td>
                        <Group wrap="nowrap" gap="xs">
                          {match?.coverUrl && (
                            <Thumb src={match.coverUrl} width={32} />
                          )}
                          {rowProgress ? (() => {
                            const hasCount = rowProgress.total != null && rowProgress.total > 0
                            const indeterminate = !rowProgress.done && rowProgress.stage !== 'Queued' && !hasCount
                            const progressValue = rowProgress.done
                              ? 100
                              : hasCount
                                ? (100 * (rowProgress.current ?? 0)) / rowProgress.total!
                                : indeterminate
                                  ? 100
                                  : 0
                            return (
                            <Stack gap={4} style={{ flex: 1 }}>
                              {indeterminate ? (
                                <Progress.Root
                                  size="sm"
                                  radius="xl"
                                  data-indeterminate=""
                                  role="progressbar"
                                  aria-label={t`Import progress`}
                                >
                                  <Progress.Section value={0} color="var(--info)" withAria={false} />
                                </Progress.Root>
                              ) : (
                                <Progress
                                  value={progressValue}
                                  animated={!rowProgress.done && hasCount}
                                  color={
                                    rowProgress.done
                                      ? rowProgress.success
                                        ? 'var(--ok)'
                                        : 'var(--danger)'
                                      : 'var(--info)'
                                  }
                                  aria-label={t`Import progress`}
                                />
                              )}
                              <Text
                                size="xs"
                                c={rowProgress.done && !rowProgress.success ? 'var(--danger)' : 'var(--ink-3)'}
                              >
                                {rowProgress.stage === 'Queued' ? (
                                  <Trans>Queued</Trans>
                                ) : (
                                  label(STAGE_LABELS[rowProgress.stage] ?? rowProgress.stage)
                                )}
                                {rowProgress.total
                                  ? ` (${rowProgress.current}/${rowProgress.total})`
                                  : ''}
                                {rowProgress.error ? ` - ${rowProgress.error}` : ''}
                              </Text>
                            </Stack>
                            )
                          })() : matches.length === 0 && !local ? (
                            <Stack gap={6} style={{ flex: 1 }}>
                              <Text size="sm" c="var(--danger)">
                                <Trans>No metadata match found.</Trans>
                              </Text>
                              <Group gap="xs" wrap="wrap">
                                <Button
                                  size="xs"
                                  variant="light"
                                  leftSection={<IconSearch size={16} />}
                                  onClick={() => setFinderFor(c)}
                                  disabled={doImport.isPending}
                                >
                                  <Trans>Find match</Trans>
                                </Button>
                                {canImportLocal && (
                                  <Button
                                    size="xs"
                                    variant="default"
                                    onClick={() => setSelection((s) => ({ ...s, [c.folderName]: LOCAL_MATCH }))}
                                    disabled={doImport.isPending}
                                  >
                                    <Trans>Import without a match</Trans>
                                  </Button>
                                )}
                              </Group>
                            </Stack>
                          ) : (
                            <Stack gap={6} style={{ flex: 1 }}>
                              <Group gap="xs" wrap="nowrap">
                                <Select
                                  aria-label={t`Metadata match for ${folderName}`}
                                  data={[
                                    { value: '', label: t`Leave out` },
                                    ...matches.map((m) => ({
                                      value: m.providerId,
                                      label: `${m.title}${m.year ? ` (${m.year})` : ''}`,
                                    })),
                                    ...(canImportLocal
                                      ? [{ value: LOCAL_MATCH, label: t`Import without a match` }]
                                      : []),
                                  ]}
                                  value={selected}
                                  onChange={(v) =>
                                    setSelection((s) => ({ ...s, [c.folderName]: v ?? '' }))
                                  }
                                  disabled={doImport.isPending}
                                  style={{ flex: 1 }}
                                />
                                {c.existingSeriesId === null && (
                                  <Tooltip label={t`Search or paste an id`}>
                                    <ActionIcon
                                      variant="subtle"
                                      aria-label={t`Find another match for ${folderName}`}
                                      onClick={() => setFinderFor(c)}
                                      disabled={doImport.isPending}
                                    >
                                      <IconSearch size={16} />
                                    </ActionIcon>
                                  </Tooltip>
                                )}
                              </Group>
                              {local && (
                                <TextInput
                                  size="xs"
                                  aria-label={t`Series title for ${folderName}`}
                                  value={localTitle}
                                  maxLength={MAX_LOCAL_TITLE}
                                  onChange={(e) => {
                                    const { value } = e.currentTarget
                                    setLocalTitles((l) => ({ ...l, [c.folderName]: value }))
                                  }}
                                  error={localTitle.trim() === '' ? t`Enter a title` : undefined}
                                  disabled={doImport.isPending}
                                />
                              )}
                            </Stack>
                          )}
                        </Group>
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
      {!doImport.isPending && (
        <RecentImports rootFolderId={rootFolderId === null ? null : Number(rootFolderId)} onUndone={afterUndo} />
      )}
      {previewItems && scannedRoot !== null && (
        <ImportPlanModal rootFolderId={scannedRoot} items={previewItems} onClose={() => setPreviewItems(null)} />
      )}
      {ignoredOpen && scannedRoot !== null && (
        <IgnoredFoldersModal rootFolderId={scannedRoot} onClose={() => setIgnoredOpen(false)} />
      )}
      {finderFor && (
        <ImportMatchFinder
          name={finderFor.folderName}
          initialQuery={finderFor.cleanedTitle}
          onPick={(m) => pickMatch(finderFor.folderName, m)}
          onClose={() => setFinderFor(null)}
        />
      )}
    </Stack>
  )
}
