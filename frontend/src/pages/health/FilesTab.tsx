import { Button, Collapse, Group, SegmentedControl, Stack, Text } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { msg, plural } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { startTransition, useId, useState, type Ref } from 'react'
import '../../styles/health-files.css'
import { FilterChip, ListToolbar } from '../../components/ui/ListToolbar'
import { LazyWindow } from '../../components/LazyOverlay'
import { FilterMenuButton } from '../../components/ListControls'
import { IconAlertTriangle, IconChevronDown, IconClock, IconDownload, IconFileImport, IconFolder, IconLink, IconListCheck, IconTrash } from '../../lib/icons'
import {
  emptyFilesVerdict,
  useHealthAction,
  type FileRef,
  type HealthOverview,
  type MissingSummary,
  type UnlinkedCase,
  type UnlinkedSummary,
} from '../../api/health'
import { ListState } from '../../components/ui/ListState'
import { WorkColumns } from '../../components/ui/WorkColumns'
import { byReason } from '../../lib/healthFailures'
import { useLastExit } from '../../lib/reflow'
import { EmptyState } from '../../components/ui/EmptyState'
import { Panel } from '../../components/ui/Panel'
import { Note } from '../../components/ui/Note'
import { TableSkeleton } from '../../components/ui/TableSkeleton'
import { MonoValue } from '../../components/ui/MonoValue'
import { formatNumber } from '../../format'
import { useLabel } from '../../i18n-context'
import { relativeTime } from '../../components/ui/time'
import { SelectionBar } from '../../components/ui/SelectionBar'
import { CASE_LABEL, FINDING_LABEL, FINDING_STATES, STATUS_LABEL, type DeleteReport } from './shared'
import { ListPager } from './parts'
import { useTabState } from '../../lib/tabStage'
import type { FilesTabState } from './useFilesTab'
import { useFileDetails } from './useFileDetails'
import { FileReview } from './FileReview'
import { FileRows } from './FileRows'
import { OperationReview } from './OperationReview'
import { SeriesRows } from './SeriesRows'

/** The good news for a finding kind with nothing open, once the library has been scanned. */
const NO_FINDING: Record<string, MessageDescriptor> = {
  missing: msg`No missing files`,
  empty: msg`No empty files`,
  corrupt: msg`No corrupt files`,
  noPages: msg`No files without pages`,
  damagedImage: msg`No damaged images`,
  duplicate: msg`No duplicate files`,
  unlinked: msg`Every file is linked`,
  sizeMismatch: msg`No size mismatches`,
  unreadable: msg`No unreadable files`,
}

/** HealthMatchService.Cases, in the order the Unlinked summary lists them: one-click first. */
const CASE_ORDER: UnlinkedCase[] = ['import', 'rival', 'noChapter', 'outside', 'unrecognized', 'identical', 'moved']

const CASE_HINT: Record<UnlinkedCase, MessageDescriptor> = {
  import: msg`Nothing holds these chapters yet, so importing just links them. Nothing to compare.`,
  rival: msg`Another file already backs the chapter. Open each one to compare the two before keeping either.`,
  noChapter: msg`The series has no chapter with this number. Refresh the series, then import.`,
  outside: msg`No series owns the folder these sit in. Bring the folder in from the Import page.`,
  unrecognized: msg`The file name has no chapter or volume number. Rename it to the library's format and rescan.`,
  identical: msg`Byte for byte the same as another file. The Duplicate filter deletes the spare copy.`,
  moved: msg`A missing file's record most likely belongs to this file. The Missing filter relinks it.`,
}

/** The archives with something to look at, their filters, and what acts on the picked ones. */
export function FilesTab({
  top,
  list,
  overview,
  setAddress,
}: {
  /** Where the page's figure leads. */
  top: Ref<HTMLDivElement>
  list: FilesTabState
  overview: { data: HealthOverview | undefined }
  setAddress: (changes: Record<string, string>, replace?: boolean) => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const {
    state,
    view,
    series,
    seriesStale,
    seriesPicks,
    search,
    setSearch,
    root,
    setRoot,
    kind,
    setKind,
    fileCase,
    setFileCase,
    page,
    setPage,
    debouncedSearch,
    grouped,
    files,
    filesStale,
    currentFiles,
    filesTotal,
    action,
    refilter,
    pickKind,
    setDeleteTargets,
    deleting,
    report,
    setReport,
    bulkWithReport,
    togglePage,
    pageCount,
    pagePicked,
    pickedOnPage,
    deletePlan,
    deletableCount,
    sparesTotal,
    sparesShown,
    moves,
    cases,
    selectedCount,
    clearPicks,
    bulkActions,
    bulkMore,
  } = list
  const active = useTabState() !== 'gone'
  const details = useFileDetails(list, active)
  const seriesView = view === 'series'
  const seriesRows = series.data ? series.data.items.length + (series.data.loose ? 1 : 0) : 0
  const showSeries = useLastExit(seriesRows)
  const showFiles = useLastExit(files.data?.items.length ?? 0)
  const allFiles = seriesView ? series.data?.files : filesTotal
  const kindCount = new Map(seriesView && !seriesStale ? series.data?.kinds.map(({ kind, count }) => [kind, count]) : [])
  const pickedSeries = seriesPicks.size
  const seriesText = plural(pickedSeries, { one: '# series', other: '# series' })
  const filesText = plural(selectedCount, { one: '# file', other: '# files' })
  const showLoose = () => {
    // Only files no record points at have a filter of their own.
    if (series.data?.loose?.groups.every((group) => group.group === 'unlinked'))
      // Together with the address, which the router changes in a transition too.
      startTransition(() =>
        refilter(() => {
          setKind('unlinked')
          setFileCase('outside')
        }),
      )
    setAddress({ view: 'files' })
  }
  const emptyVerdict = emptyFilesVerdict(overview.data, state, !!debouncedSearch || !!root || !!fileCase)
  const { lastFullScan, files: fileCount = 0 } = overview.data ?? {}
  const lastFullScanAt = lastFullScan?.status === 'completed' ? relativeTime(lastFullScan.finishedAt) : null

  const empty = (
    <EmptyState
      compact
      framed
      mood={emptyVerdict === 'clean' ? 'pleased' : 'asleep'}
      title={
        emptyVerdict !== 'clean'
          ? t`No files match`
          : kind && NO_FINDING[kind]
            ? renderLabel(NO_FINDING[kind])
            : t`No open file problems`
      }
      description={
        emptyVerdict === 'neverScanned'
          ? t`Run a scan to inventory the library.`
          : emptyVerdict === 'clean' && lastFullScanAt
            ? plural(fileCount, {
                one: `# file was scanned ${lastFullScanAt}.`,
                other: `All # files were scanned ${lastFullScanAt}.`,
              })
            : undefined
      }
    />
  )

  return (
    <WorkColumns>
      <Stack ref={top} className="health-figure-target">
        <ListToolbar
          label={t`Search and filter files`}
          search={{
            value: search,
            onChange: (value) => refilter(() => setSearch(value)),
            onClear: () => refilter(() => setSearch('')),
            placeholder: seriesView ? t`Search titles and file paths` : t`Search file paths`,
            pending: search !== debouncedSearch || (debouncedSearch !== '' && (seriesView ? series : files).isPlaceholderData),
          }}
          filterCount={(kind ? 1 : 0) + (root ? 1 : 0)}
          filters={
            <>
              <FilterMenuButton
                icon={IconListCheck}
                label={t`State`}
                anyLabel={t`All states`}
                value={state}
                onChange={(v) => setAddress({ state: v ?? 'all' }, true)}
                options={FINDING_STATES.map((value) => ({ value, label: renderLabel(STATUS_LABEL[value]) }))}
              />
              <FilterMenuButton
                icon={IconAlertTriangle}
                label={t`Finding`}
                anyLabel={t`All findings`}
                value={kind}
                onChange={pickKind}
                options={Object.keys(FINDING_LABEL)
                  .filter((value) => value !== 'ambiguousNames')
                  .map((value) => ({ value, label: renderLabel(FINDING_LABEL[value]), count: kindCount.get(value) }))}
              />
              {(overview.data?.roots.length ?? 0) > 0 && (
                <FilterMenuButton
                  icon={IconFolder}
                  label={t`Root folder`}
                  anyLabel={t`All roots`}
                  value={root}
                  onChange={(v) => refilter(() => setRoot(v))}
                  options={overview.data?.roots.map((r) => ({ value: String(r.id), label: r.path })) ?? []}
                />
              )}
            </>
          }
          count={
            allFiles != null &&
            (grouped && !seriesView ? (
              <Plural value={allFiles} one="# set of copies" other="# sets of copies" />
            ) : (
              <Plural value={allFiles} one="# file" other="# files" />
            ))
          }
          shown={seriesView ? series.data?.total : filesTotal}
          view={
            <SegmentedControl
              size="xs"
              aria-label={t`One row for each`}
              value={view}
              onChange={(next) => setAddress({ view: next })}
              data={[
                { value: 'series', label: t`Series` },
                { value: 'files', label: t`Files` },
              ]}
            />
          }
          chips={
            (kind || root) && (
              <>
                {kind && <FilterChip label={renderLabel(FINDING_LABEL[kind] ?? kind)} onRemove={() => pickKind(null)} />}
                {kind === 'unlinked' && fileCase && (
                  <FilterChip label={renderLabel(CASE_LABEL[fileCase])} onRemove={() => refilter(() => setFileCase(null))} />
                )}
                {root && (
                  <FilterChip
                    label={overview.data?.roots.find((r) => String(r.id) === root)?.path ?? root}
                    onRemove={() => refilter(() => setRoot(null))}
                  />
                )}
              </>
            )
          }
          onClear={() =>
            refilter(() => {
              setSearch('')
              setRoot(null)
              setKind(null)
              setFileCase(null)
            })
          }
        />

        {selectedCount === 0 && sparesTotal > 0 && (
          <Panel p="xs" className="health-bulk-bar">
            <Text size="sm">
              <Plural
                value={sparesTotal}
                one="# spare copy is identical to a file that stays, and no chapter reads from it."
                other="# spare copies are identical to files that stay, and no chapter reads from them."
              />
            </Text>
            <Button
              size="xs"
              color="var(--danger)"
              variant="light"
              leftSection={<IconTrash size={16} />}
              disabled={filesStale}
              onClick={() => {
                const current = currentFiles?.spares
                if (current) setDeleteTargets({ files: [], spares: current.items, kept: [], gone: 0 })
              }}
            >
              {sparesShown < sparesTotal ? (
                <Trans>Delete the first {sparesShown}</Trans>
              ) : (
                <Plural value={sparesShown} one="Delete the spare copy" other="Delete all # spare copies" />
              )}
            </Button>
          </Panel>
        )}

        {selectedCount === 0 && moves && (
          <MissingBar
            // One row for each series says what is gone or on hold in it, and does something about it.
            moves={seriesView ? { ...moves, gone: [], onHold: [] } : moves}
            action={action}
            disabled={filesStale}
            onRelinkAll={() => {
              const current = currentFiles?.moves
              if (!current) return
              bulkWithReport(
                '/moves/bulk',
                {
                  items: current.items.map((m) => ({
                    fileId: m.fileId,
                    version: m.version,
                    targetId: m.targetId,
                    targetVersion: m.targetVersion,
                  })),
                },
                ({ relinked = 0 }) => plural(relinked, { one: 'Relinked # file', other: 'Relinked # files' }),
              )
            }}
            onFetch={(items) => {
              if (filesStale) return
              bulkWithReport(
                '/repairs/bulk',
                { files: items.map(({ id: fileId, version }) => ({ fileId, version })) },
                ({ requested = 0 }) => plural(requested, { one: 'Requested # replacement', other: 'Requested # replacements' }),
              )
            }}
            onClear={(items) => {
              if (filesStale) return
              setDeleteTargets({ files: items, spares: [], kept: [], gone: items.length })
            }}
          />
        )}

        {cases && (
          <CasesBar
            cases={cases}
            active={fileCase}
            select={(next) => refilter(() => setFileCase(next))}
            pending={action.isPending && action.variables?.path === '/imports'}
            disabled={filesStale}
            onImportAll={() => {
              const current = currentFiles?.cases
              if (!current) return
              bulkWithReport('/imports', { fileIds: current.importable.items.map((f) => f.id) }, ({ linked = 0 }) =>
                plural(linked, { one: 'Imported # archive', other: 'Imported # archives' }),
              )
            }}
          />
        )}

        {report && (
          <Note tone="danger" role="alert" closeLabel={t`Dismiss`} onClose={() => setReport(null)}>
            <Text size="sm">{report.summary}</Text>
            <LeftOut failures={report.failures} />
          </Note>
        )}

        {seriesView && (
          <ListState
            query={series}
            count={showSeries ? 1 : 0}
            skeleton={<TableSkeleton columns={5} rowHeight={65} />}
            errorTitle={t`Couldn't load the files`}
            empty={empty}
          >
            {series.data && <SeriesRows data={series.data} list={list} details={details} showLoose={showLoose} />}
          </ListState>
        )}
        {!seriesView && (
          <ListState
            query={files}
            count={showFiles ? 1 : 0}
            skeleton={<TableSkeleton columns={6} />}
            errorTitle={t`Couldn't load the files`}
            empty={empty}
          >
            {files.data && <FileRows data={files.data} list={list} details={details} />}
          </ListState>
        )}
        <ListPager page={page} onChange={setPage} total={seriesView ? series.data?.total : files.data?.total} />
      </Stack>
      <FileReview details={details} />
      <LazyWindow onClose={details.closeOperation}>
        {active && details.operation && (
          <OperationReview
            key={details.operation.id}
            id={details.operation.id}
            close={details.closeOperation}
            open={details.showOperation}
          />
        )}
      </LazyWindow>
      <SelectionBar
        open={active && selectedCount > 0}
        label={t`Selected files`}
        count={selectedCount}
        countLabel={seriesView ? (pickedSeries > 0 ? t`${seriesText}, ${filesText}` : filesText) : undefined}
        countNote={
          !seriesView && pickedOnPage < selectedCount
            ? plural(pickedOnPage, { one: '# on this page', other: '# on this page' })
            : undefined
        }
        all={{
          label: plural(pageCount, { one: 'All # on this page', other: 'All # on this page' }),
          pressed: pagePicked,
          onToggle: () => togglePage(!pagePicked),
        }}
        actions={bulkActions}
        more={[bulkMore]}
        danger={[
          {
            key: 'delete',
            label:
              deletableCount === 0
                ? t`Delete`
                : plural(deletableCount, { one: 'Delete # archive', other: 'Delete # archives' }),
            icon: IconTrash,
            onRun: () => setDeleteTargets(deletePlan),
            loading: deleting,
            reason: deletableCount === 0 ? t`These are the copies that stay` : undefined,
          },
        ]}
        busy={action.isPending || deleting}
        onClose={clearPicks}
      />
    </WorkColumns>
  )
}

/** Why files were left out: a line for each reason. A series can bring hundreds of paths, so those wait behind a button. */
function LeftOut({ failures }: { failures: DeleteReport['failures'] }) {
  const [open, setOpen] = useState(false)
  const id = useId()
  const reasons = byReason(failures)
  return (
    <>
      <ul className="health-report-reasons">
        {reasons.map(({ message, files }) => (
          <Text key={message} component="li" size="sm">
            <Plural value={files.length} one={`# file: ${message}`} other={`# files: ${message}`} />
          </Text>
        ))}
      </ul>
      <Button
        size="compact-xs"
        variant="subtle"
        px={0}
        aria-expanded={open}
        aria-controls={id}
        rightSection={<IconChevronDown size={12} className="health-disclosure-chevron" data-open={open || undefined} />}
        onClick={() => setOpen((now) => !now)}
      >
        {open ? <Trans>Hide the list</Trans> : <Trans>Show files</Trans>}
      </Button>
      <Collapse expanded={open} id={id}>
        <div className="health-report-files">
          {reasons.map(({ message, files }) => (
            <div key={message}>
              {reasons.length > 1 && (
                <Text size="xs" fw={600} mt="xs">
                  {message}
                </Text>
              )}
              {files.map((file) => (
                <Text key={file.id} size="xs">
                  {file.relativePath}
                </Text>
              ))}
            </div>
          ))}
        </div>
      </Collapse>
    </>
  )
}

/**
 * The Missing filter's two answers above the table: files found again at a new path, relinked in
 * one go, and files gone for good, grouped by folder because a deleted or renamed series folder
 * takes every file in it along. Folders of an offline root are listed without a fix.
 */
function MissingBar({
  moves,
  action,
  disabled,
  onRelinkAll,
  onFetch,
  onClear,
}: {
  moves: MissingSummary
  action: ReturnType<typeof useHealthAction>
  disabled?: boolean
  onRelinkAll: () => void
  onFetch: (items: FileRef[]) => void
  onClear: (items: FileRef[]) => void
}) {
  const { total, weak, items, gone, onHold } = moves
  const shown = items.length
  if (total === 0 && weak === 0 && gone.length === 0 && onHold.length === 0) return null
  return (
    <Panel p="sm" className="health-summary">
      {total > 0 && (
        <div className="health-summary-row">
          <div>
            <Text size="sm" fw={600}>
              <Plural value={total} one="# file found at a new path" other="# files found at a new path" />
            </Text>
            <Text size="xs" c="var(--ink-3)">
              <Trans>
                Most likely a folder renamed or reorganised outside Maki. Relinking points the records at the files
                where they are now; nothing on disk moves.
              </Trans>
            </Text>
          </div>
          <Button
            size="xs"
            leftSection={<IconLink size={16} />}
            loading={action.isPending && action.variables?.path === '/moves/bulk'}
            disabled={disabled || (action.isPending && action.variables?.path !== '/moves/bulk')}
            onClick={onRelinkAll}
          >
            {shown < total ? <Trans>Relink the first {shown}</Trans> : <Plural value={shown} one="Relink it" other="Relink all #" />}
          </Button>
        </div>
      )}
      {weak > 0 && (
        <Text size="xs" c="var(--ink-3)" className="health-summary-row">
          <Plural
            value={weak}
            one="# more matches a file by name only. Open it to compare before relinking."
            other="# more match a file by name only. Open each to compare before relinking."
          />
        </Text>
      )}
      {gone.map((group) => {
        const { folder, count } = group
        const taken = group.items.length
        const left = count - taken
        return (
          <div key={folder} className="health-summary-row">
            <div className="health-summary-label">
              <MonoValue value={folder || '/'} fz="var(--type-meta)" />
              <Text size="xs" c="var(--ink-3)">
                <Plural value={count} one="# file gone, nowhere else in the library" other="# files gone, nowhere else in the library" />
              </Text>
              {left > 0 && (
                <Text size="xs" c="var(--ink-3)">
                  <Trans>
                    {taken} at a time.{' '}
                    <Plural value={left} one="The other # stays in the list." other="The other # stay in the list." />
                  </Trans>
                </Text>
              )}
            </div>
            <Group gap="xs" wrap="nowrap">
              <Button
                size="xs"
                variant="default"
                leftSection={<IconDownload size={16} />}
                disabled={disabled || action.isPending}
                onClick={() => onFetch(group.items)}
              >
                {left > 0 ? (
                  <Trans>
                    Download {taken} of {count}
                  </Trans>
                ) : (
                  <Trans>Download again</Trans>
                )}
              </Button>
              <Button size="xs" color="var(--danger)" variant="light" disabled={disabled} onClick={() => onClear(group.items)}>
                {left > 0 ? (
                  <Trans>
                    Clear {taken} of {count}
                  </Trans>
                ) : (
                  <Trans>Clear records</Trans>
                )}
              </Button>
            </Group>
          </div>
        )
      })}
      {onHold.map(({ folder, count }) => (
        <div key={`held:${folder}`} className="health-summary-row">
          <div className="health-summary-label">
            <MonoValue value={folder || '/'} fz="var(--type-meta)" />
            <Text size="xs" c="var(--ink-3)">
              <Plural value={count} one="# file" other="# files" />
            </Text>
          </div>
          <Text size="sm" c="var(--ink-3)" className="health-on-hold">
            <IconClock size={16} aria-hidden />
            <Trans>On hold</Trans>
          </Text>
        </div>
      ))}
    </Panel>
  )
}

/**
 * The Unlinked filter sorted by what each file needs. The ones that only need importing go in one
 * click; every other case filters the table down to itself and says what to do about it.
 */
function CasesBar({
  cases,
  active,
  select,
  pending,
  disabled,
  onImportAll,
}: {
  cases: UnlinkedSummary
  active: UnlinkedCase | null
  select: (next: UnlinkedCase | null) => void
  pending: boolean
  disabled?: boolean
  onImportAll: () => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const count = (c: UnlinkedCase) => cases.counts.find((x) => x.case === c)?.count ?? 0
  const present = CASE_ORDER.filter((c) => count(c) > 0)
  if (present.length === 0) return null
  const importShown = cases.importable.items.length
  const importTotal = cases.importable.total

  return (
    <Panel p="sm" className="health-summary">
      {present.map((c) => {
        const n = count(c)
        const label = renderLabel(CASE_LABEL[c])
        return (
          <div key={c} className="health-summary-row" data-active={active === c || undefined}>
            <div>
              <Text size="sm" fw={600}>
                {formatNumber(n)} {label}
              </Text>
              <Text size="xs" c="var(--ink-3)">
                {renderLabel(CASE_HINT[c])}
              </Text>
              {c === 'outside' && (
                <ul className="health-copy-list">
                  {cases.outside.map((o) => {
                    const { folder, count: inFolder } = o
                    return (
                      <li key={folder}>
                        <MonoValue value={folder} fz="var(--type-meta)" />
                        <Text size="xs" c="var(--ink-4)">
                          {formatNumber(inFolder)}
                        </Text>
                      </li>
                    )
                  })}
                </ul>
              )}
            </div>
            <Group gap="xs" wrap="nowrap">
              {c === 'import' && (
                <Button size="xs" leftSection={<IconFileImport size={16} />} loading={pending} disabled={disabled} onClick={onImportAll}>
                  {importShown < importTotal ? (
                    <Trans>Import the first {importShown}</Trans>
                  ) : (
                    <Plural value={importShown} one="Import it" other="Import all #" />
                  )}
                </Button>
              )}
              {c === 'outside' && (
                <Button component={Link} to="/import" size="xs" variant="default">
                  <Trans>Import page</Trans>
                </Button>
              )}
              <Button
                size="xs"
                variant={active === c ? 'light' : 'subtle'}
                aria-pressed={active === c}
                aria-label={active === c ? t`Show all unlinked files` : t`Show only: ${label}`}
                onClick={() => select(active === c ? null : c)}
              >
                {active === c ? <Trans>Show all</Trans> : <Trans>Show</Trans>}
              </Button>
            </Group>
          </div>
        )
      })}
    </Panel>
  )
}
