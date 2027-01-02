import { useEffect, useId, useMemo, useRef, useState, type ReactNode } from 'react'
import { Badge, Button, Checkbox, Group, Loader, Radio, ScrollArea, Stack, Text } from '@mantine/core'
import { IconFolder, IconRefresh, IconTrash } from '../lib/icons'
import { ModalFooter, ModalHeading } from './ui/ModalShell'
import { Modal } from './ui/Modal'
import { Callout } from './ui/Callout'
import { EmptyState } from './ui/EmptyState'
import { ListError } from './ui/ListState'
import { ConfirmDialog } from './ui/ConfirmDialog'
import { ProgressBar } from './ui/ProgressBar'
import { notifications } from '../lib/toast'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { msg, plural } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import {
  useApplyRelink,
  useRelinkPlan,
  type RelinkOptions,
  type RelinkPlanChapter,
  type RelinkPlanFile,
  type RelinkProblemReason,
} from '../api/hooks'
import { useAuth } from '../auth/AuthProvider'
import { formatBytes } from '../format'
import { useLabel } from '../i18n-context'
import { AllNone, MapLegend, useRangeText } from './ChapterMapParts'
import { MODAL_SIZE } from './ui/modalSizes'
import { Tooltip } from './ui/Tooltip'

const BASIS_LABELS: Record<string, MessageDescriptor> = {
  pageMarkers: msg`From its pages`,
  volumeRange: msg`From metadata`,
  fileName: msg`From its name`,
  estimated: msg`Estimated`,
  existing: msg`Kept as linked`,
}

const BASIS_HINTS: Record<string, MessageDescriptor> = {
  pageMarkers: msg`The chapter numbers are in the archive's page file names. Certain.`,
  volumeRange: msg`The provider assigns these chapters to this volume. Usually right, compilation boundaries can differ.`,
  fileName: msg`The file is named for its chapter.`,
  estimated: msg`A proportional guess for a finished series whose volumes are all on disk. Only used when nothing better covers the chapter.`,
  existing: msg`Nothing in the file explains these chapters, so the link you have today is trusted.`,
}

const CELL_STATE_LABELS: Record<string, MessageDescriptor> = {
  movesToVolume: msg`moves onto a volume`,
  becomesReadable: msg`becomes readable`,
  unchanged: msg`unchanged`,
  kept: msg`kept where it is`,
  availableNotLinked: msg`file on disk, not linked`,
  missing: msg`missing`,
}

const CELL_CLASS: Record<string, string> = {
  movesToVolume: 'is-move',
  becomesReadable: 'is-fill',
  unchanged: 'is-static',
  kept: 'is-pin',
  availableNotLinked: 'is-avail is-static',
  missing: 'is-off',
}

const PROBLEMS: Record<RelinkProblemReason, { title: MessageDescriptor; cause: MessageDescriptor }> = {
  libraryOffline: {
    title: msg`The library folder can't be reached`,
    cause: msg`The drive or network share it is on is probably off or not mounted.`,
  },
  folderGone: {
    title: msg`The series folder is gone`,
    cause: msg`It was probably renamed, moved or deleted outside Maki.`,
  },
  outsideLibrary: {
    title: msg`The folder leads outside the library`,
    cause: msg`It is a link to a place outside the library folder, and Maki doesn't follow those.`,
  },
  unreadable: {
    title: msg`Maki may not read this folder`,
    cause: msg`The account Maki runs as has no read access to it.`,
  },
  noComics: {
    title: msg`This folder holds no comic files`,
    cause: msg`They were probably moved to another folder.`,
  },
}

interface Row {
  key: string
  kind: 'volume' | 'fill'
  paths: string[]
  /** File name for a lone file, else null and the row names its count. */
  fileName: string | null
  fileCount: number
  /** Gained chapter labels, in chapter order. */
  labels: string[]
  basis: string | null
  excluded: boolean
}

/**
 * Turns the plan's files into the rows the dialog offers: volumes that take chapters, and
 * single files that fill chapters marked missing, the latter collapsed into runs of consecutive
 * chapters so twelve files are one line and one checkbox.
 */
function buildRows(files: RelinkPlanFile[], chapters: RelinkPlanChapter[]): Row[] {
  const numberByLabel = new Map(chapters.map((c) => [c.label, c.number]))
  const rows: Row[] = []
  const gaining = files.filter((f) => f.gains.length > 0 && !f.excluded)

  for (const f of gaining.filter((f) => f.isVolume)) {
    rows.push({
      key: f.relativePath,
      kind: 'volume',
      paths: [f.relativePath],
      fileName: f.fileName,
      fileCount: 1,
      labels: f.gains.map((g) => g.label),
      basis: f.confidence,
      excluded: false,
    })
  }

  const singles = gaining
    .filter((f) => !f.isVolume && f.recognized)
    .map((f) => ({ f, n: numberByLabel.get(f.gains[0].label) ?? null }))
    .sort((a, b) => (a.n ?? Infinity) - (b.n ?? Infinity))
  let run: { files: RelinkPlanFile[]; last: number | null; basis: string | null } | null = null
  const flush = () => {
    if (!run) return
    rows.push({
      key: run.files[0].relativePath,
      kind: 'fill',
      paths: run.files.map((x) => x.relativePath),
      fileName: run.files.length === 1 ? run.files[0].fileName : null,
      fileCount: run.files.length,
      labels: run.files.flatMap((x) => x.gains.map((g) => g.label)),
      basis: run.basis,
      excluded: false,
    })
    run = null
  }
  for (const { f, n } of singles) {
    const contiguous =
      run !== null &&
      n !== null &&
      run.last !== null &&
      Number.isInteger(n) &&
      n === run.last + 1 &&
      f.gains.length === 1 &&
      run.basis === f.confidence
    if (contiguous && run) {
      run.files.push(f)
      run.last = n
    } else {
      flush()
      run = { files: [f], last: f.gains.length === 1 ? n : null, basis: f.confidence }
    }
  }
  flush()
  return rows
}

/**
 * The relink dialog: pick which files to trust, watch the chapter map answer, then relink.
 * Every toggle re-plans on the server with the same exclusions the apply call will carry, so
 * the map is the plan, not a picture of it.
 */
export function RelinkFilesModal({
  seriesId,
  opened,
  onClose,
  onChangeFolder,
}: {
  seriesId: number
  opened: boolean
  onClose: () => void
  /** Opens the window that moves the series to another folder. Left out for whoever may not. */
  onChangeFolder?: () => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { can } = useAuth()
  const canDelete = can('DeleteSeries')
  const deleteHintId = useId()
  const [excluded, setExcluded] = useState<Set<string>>(new Set())
  const [pinned, setPinned] = useState<Set<number>>(new Set())
  const [leftover, setLeftover] = useState<'keep' | 'delete'>('keep')
  const [askDelete, setAskDelete] = useState(false)
  // An excluded file gains nothing in the next plan, so its row would vanish and could never
  // be ticked back on. Remember each row as it was when it was last offered.
  const rowMemory = useRef(new Map<string, Row>())

  const options = useMemo<RelinkOptions>(
    () => ({ excludedPaths: [...excluded].sort(), pinnedChapterIds: [...pinned].sort((a, b) => a - b) }),
    [excluded, pinned],
  )
  const { data: plan, isLoading, isFetching, isError, error, refetch } = useRelinkPlan(seriesId, options, opened)
  const apply = useApplyRelink(seriesId)

  useEffect(() => {
    if (opened) {
      setExcluded(new Set())
      setPinned(new Set())
      setLeftover('keep')
      setAskDelete(false)
      rowMemory.current.clear()
    }
  }, [opened])

  const rows = useMemo(() => {
    if (!plan) return []
    const live = buildRows(plan.files ?? [], plan.chapters ?? [])
    for (const row of live) rowMemory.current.set(row.key, row)
    const excludedRows = [...rowMemory.current.values()]
      .filter((row) => row.paths.every((p) => excluded.has(p)))
      .map((row) => ({ ...row, excluded: true }))
    const all = [...live, ...excludedRows]
    const first = (row: Row) => {
      const n = Number(row.labels[0])
      return Number.isNaN(n) ? Infinity : n
    }
    return all.sort((a, b) => first(a) - first(b))
  }, [plan, excluded])

  const volumeRows = rows.filter((r) => r.kind === 'volume')
  const fillRows = rows.filter((r) => r.kind === 'fill')

  const setRows = (targets: Row[], off: boolean) =>
    setExcluded((prev) => {
      const next = new Set(prev)
      for (const row of targets) {
        for (const p of row.paths) {
          if (off) next.add(p)
          else next.delete(p)
        }
      }
      return next
    })
  const togglePinned = (id: number) =>
    setPinned((prev) => {
      const next = new Set(prev)
      if (next.has(id)) next.delete(id)
      else next.add(id)
      return next
    })

  const counts = useMemo(() => {
    const c = { moves: 0, fills: 0, kept: 0 }
    for (const ch of plan?.chapters ?? []) {
      if (ch.state === 'movesToVolume') c.moves++
      else if (ch.state === 'becomesReadable') c.fills++
      else if (ch.state === 'kept') c.kept++
    }
    return c
  }, [plan])
  const total = counts.moves + counts.fills
  // A file's chapters are the ones it holds after the plan.
  const onDisk = useMemo(() => {
    let now = 0
    let after = 0
    for (const f of plan?.files ?? []) {
      after += f.chapters.length
      now += f.chapters.length - f.gains.length + f.loses.length
    }
    return { now, after }
  }, [plan])
  const chapterCount = plan?.chapters.length ?? 0
  const problem = plan?.problem
  const emptied = plan?.supersededCount ?? 0
  const emptiedSize = formatBytes(plan?.supersededBytes ?? 0)
  const completeVolumes =
    plan?.files.filter((f) => f.isVolume && f.gains.length === 0 && f.loses.length === 0 && f.chapters.length > 0 && !f.excluded).length ?? 0
  const unmatched = plan?.unrecognized ?? 0
  const showNumbers = (plan?.chapters.length ?? 0) <= 40
  const deleting = leftover === 'delete' && emptied > 0
  const nothingToDo = plan !== undefined && !problem && rows.length === 0 && total === 0 && emptied === 0

  const superseded = plan?.files.filter((f) => f.superseded) ?? []
  const confirming = askDelete && deleting

  const confirm = () => {
    apply.mutate(
      {
        ...options,
        deleteSuperseded: deleting,
        confirmedSuperseded: superseded.map((f) => f.relativePath),
      },
      {
        onSuccess: (r) => {
          const moved = plural(r.moved, { one: '# chapter relinked', other: '# chapters relinked' })
          const freed = formatBytes(r.freedBytes)
          const deleted = plural(r.deleted, { one: '# file moved to the recycle bin', other: '# files moved to the recycle bin' })
          notifications.show({
            message: r.deleted > 0 ? `${moved}, ${deleted} (${freed})` : moved,
            color: r.failed > 0 ? 'var(--warn)' : 'var(--ok)',
          })
          if (r.kept > 0) {
            notifications.show({
              message: plural(r.kept, {
                one: '# file kept on disk because another series still uses it',
                other: '# files kept on disk because another series still uses them',
              }),
            })
          }
          if (r.failed > 0) {
            notifications.show({
              message: plural(r.failed, {
                one: '# file stays on disk: the recycle bin could not take it',
                other: '# files stay on disk: the recycle bin could not take them',
              }),
              color: 'var(--warn)',
            })
          }
          setAskDelete(false)
          onClose()
        },
      },
    )
  }

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      dirty={excluded.size > 0 || pinned.size > 0}
      title={<ModalHeading title={t`Relink files`} />}
      size={MODAL_SIZE.wide}
    >
      <Stack gap="md">
        {plan && !problem && chapterCount > 0 && (
          <div className="relink-bars">
            <DiskBar label={<Trans>Now</Trans>} onDisk={onDisk.now} total={chapterCount} />
            <DiskBar label={<Trans>After relinking</Trans>} onDisk={onDisk.after} total={chapterCount} />
          </div>
        )}
        {plan && !problem && !!plan.emptyFolders?.length && (
          <Callout tone="warn" title={<Trans>No files left in a folder of this series</Trans>}>
            {plan.emptyFolders.map((folder) => (
              <div key={folder} className="relink-problem-folder">
                {folder}
              </div>
            ))}
            <Trans>Chapters linked to files there stay as they are.</Trans>
          </Callout>
        )}
        {isLoading ? (
          <Group py="md" gap="xs">
            <Loader size="sm" />
            <Text size="sm" c="var(--ink-3)">
              <Trans>Reading the folder and every volume archive…</Trans>
            </Text>
          </Group>
        ) : isError || !plan ? (
          <ListError
            title={t`Could not build a plan for this series.`}
            error={error}
            onRetry={refetch}
            retrying={isFetching}
          />
        ) : problem ? (
          <Callout
            tone="danger"
            role="alert"
            title={renderLabel(PROBLEMS[problem.reason].title)}
            actions={
              <>
                <Button
                  size="xs"
                  variant="default"
                  leftSection={<IconRefresh size={16} />}
                  loading={isFetching}
                  onClick={() => void refetch()}
                >
                  <Trans>Try again</Trans>
                </Button>
                {onChangeFolder && (
                  <Button size="xs" variant="default" leftSection={<IconFolder size={16} />} onClick={onChangeFolder}>
                    <Trans>Change folder</Trans>
                  </Button>
                )}
              </>
            }
          >
            {problem.folder && <div className="relink-problem-folder">{problem.folder}</div>}
            {renderLabel(PROBLEMS[problem.reason].cause)}
          </Callout>
        ) : nothingToDo ? (
          <EmptyState
            compact
            mood={onDisk.now < chapterCount ? undefined : 'pleased'}
            title={
              onDisk.now < chapterCount
                ? t`No file here holds a missing chapter.`
                : t`Every chapter is already on the best file available.`
            }
            description={
              unmatched > 0 ? (
                <Plural
                  value={unmatched}
                  one="# file could not be matched to a chapter. Link it by hand on the Files tab."
                  other="# files could not be matched to a chapter. Link them by hand on the Files tab."
                />
              ) : undefined
            }
          />
        ) : (
          <>
            <Text size="sm" c="var(--ink-3)">
              {onDisk.after <= onDisk.now && onDisk.now < chapterCount && (
                <>
                  <Trans>No file here holds a missing chapter.</Trans>{' '}
                </>
              )}
              <Trans>Tick what to trust. Nothing changes until you press Relink.</Trans>
            </Text>

            <Stack gap={6}>
              {rows.length > 0 && (
              <div className="relink-groups">
                {volumeRows.length > 0 && (
                  <>
                    <div className="relink-section">
                      <Text size="xs" fw={600} c="var(--ink-4)">
                        <Trans>Volumes that hold chapters still read from single files</Trans>
                      </Text>
                      <AllNone onAll={() => setRows(volumeRows, false)} onNone={() => setRows(volumeRows, true)} />
                    </div>
                    {volumeRows.map((row) => (
                      <PlanRow key={row.key} row={row} onToggle={() => setRows([row], !row.excluded)} renderLabel={renderLabel} />
                    ))}
                  </>
                )}
                {fillRows.length > 0 && (
                  <>
                    <div className="relink-section">
                      <Text size="xs" fw={600} c="var(--ink-4)">
                        <Trans>Files that hold chapters marked missing</Trans>
                      </Text>
                      <AllNone onAll={() => setRows(fillRows, false)} onNone={() => setRows(fillRows, true)} />
                    </div>
                    {fillRows.map((row) => (
                      <PlanRow key={row.key} row={row} onToggle={() => setRows([row], !row.excluded)} renderLabel={renderLabel} />
                    ))}
                  </>
                )}
              </div>
              )}
              {(completeVolumes > 0 || unmatched > 0) && (
                <Text size="xs" c="var(--ink-4)">
                  <Trans>Not listed:</Trans>{' '}
                  {completeVolumes > 0 && (
                    <Plural value={completeVolumes} one="# volume already complete" other="# volumes already complete" />
                  )}
                  {completeVolumes > 0 && unmatched > 0 && (
                    <>
                      {' '}
                      <Trans>and</Trans>{' '}
                    </>
                  )}
                  {unmatched > 0 && (
                    <>
                      <Plural
                        value={unmatched}
                        one="# file Maki could not match to a chapter"
                        other="# files Maki could not match to a chapter"
                      />
                      {'. '}
                      <Trans>Link those by hand on the Files tab.</Trans>
                    </>
                  )}
                  {completeVolumes > 0 && unmatched === 0 && '.'}
                </Text>
              )}
            </Stack>

            <Stack gap={6}>
              <Group justify="space-between" align="baseline" gap="sm" wrap="wrap">
                <Text size="sm" fw={700} c="var(--ink-hi)">
                  <Trans>Every chapter after</Trans>{' '}
                  <Text span size="sm" fw={400} c="var(--ink-3)">
                    <Trans>click one to keep it where it is</Trans>
                  </Text>
                </Text>
                <Group gap={10} wrap="wrap">
                  <MapLegend className="is-move" label={renderLabel(CELL_STATE_LABELS.movesToVolume)} />
                  <MapLegend className="is-fill" label={renderLabel(CELL_STATE_LABELS.becomesReadable)} />
                  <MapLegend className="" label={renderLabel(CELL_STATE_LABELS.unchanged)} />
                  <MapLegend className="is-avail" label={renderLabel(CELL_STATE_LABELS.availableNotLinked)} />
                  <MapLegend className="is-off" label={renderLabel(CELL_STATE_LABELS.missing)} />
                  <MapLegend className="is-pin" label={renderLabel(CELL_STATE_LABELS.kept)} />
                </Group>
              </Group>
              <div
                style={{
                  padding: '10px 10px 6px',
                  border: '1px solid var(--border)',
                  borderRadius: 'var(--radius-surface)',
                  background: 'color-mix(in srgb, var(--surface-2) 46%, transparent)',
                  opacity: isFetching ? 0.7 : 1,
                  transition: 'opacity var(--dur-medium) var(--ease-move)',
                }}
              >
                <ScrollArea.Autosize mah={220}>
                  <div className="relink-map">
                    {plan.chapters.map((ch) => {
                      const { label } = ch
                      const stateText = renderLabel(CELL_STATE_LABELS[ch.state] ?? ch.state)
                      const detail = ch.toLabel ? `${stateText} (${ch.toLabel})` : stateText
                      const pinnable = ch.state === 'movesToVolume' || ch.state === 'becomesReadable' || ch.state === 'kept'
                      return (
                        <button
                          key={ch.id}
                          type="button"
                          className={`relink-cell tnum ${CELL_CLASS[ch.state] ?? ''}`}
                          title={t`Ch. ${label}: ${detail}`}
                          aria-label={t`Ch. ${label}: ${detail}`}
                          aria-pressed={ch.state === 'kept'}
                          disabled={!pinnable}
                          onClick={() => togglePinned(ch.id)}
                        >
                          {showNumbers || (ch.number !== null && Number.isInteger(ch.number) && ch.number % 5 === 0) ? label : ''}
                        </button>
                      )
                    })}
                  </div>
                </ScrollArea.Autosize>
                <Group justify="space-between" mt={6} px={2}>
                  <Text size="xs" c="var(--ink-3)">
                    <Trans>Hover a cell for its number.</Trans>
                  </Text>
                  <Group gap={6}>
                    <Text size="xs" c="var(--ink-2)" className="tnum">
                      <Plural value={counts.kept} one="# kept" other="# kept" />
                    </Text>
                    <Button size="compact-xs" variant="subtle" disabled={pinned.size === 0} onClick={() => setPinned(new Set())}>
                      <Trans>Clear</Trans>
                    </Button>
                  </Group>
                </Group>
              </div>
            </Stack>

            <Stack gap={8} className="relink-outcome" p="sm">
              <Text size="sm">
                {total > 0 || counts.kept > 0 ? (
                  <>
                    <Plural value={counts.moves} one="# chapter moves onto a volume" other="# chapters move onto volumes" />
                    {', '}
                    <Plural value={counts.fills} one="# becomes readable" other="# become readable" />
                    {counts.kept > 0 && (
                      <>
                        {', '}
                        <Plural value={counts.kept} one="# kept where it is" other="# kept where they are" />
                      </>
                    )}
                    {'. '}
                  </>
                ) : (
                  <>
                    <Trans>Every chapter is already on the best file available.</Trans>{' '}
                  </>
                )}
                {emptied > 0 && (
                  <>
                    <Plural value={emptied} one="# single file ends up holding nothing" other="# single files end up holding nothing" />
                    {', '}
                    <Text span size="sm">
                      {emptiedSize}
                    </Text>
                    {'.'}
                  </>
                )}
              </Text>
              {emptied > 0 && (
                <Radio.Group value={leftover} onChange={(v) => setLeftover(v === 'delete' ? 'delete' : 'keep')}>
                  <Group gap="lg">
                    <Radio
                      value="keep"
                      size="xs"
                      label={<Plural value={emptied} one="Keep that file" other="Keep those # files" />}
                    />
                    <Radio
                      value="delete"
                      size="xs"
                      disabled={!canDelete}
                      aria-describedby={canDelete ? undefined : deleteHintId}
                      label={
                        <>
                          <Trans>Move them to the recycle bin ({emptiedSize})</Trans>
                        </>
                      }
                    />
                  </Group>
                  {!canDelete && (
                    <Text id={deleteHintId} size="xs" c="var(--ink-3)" mt={6}>
                      <Trans>Deleting files needs the Delete series permission.</Trans>
                    </Text>
                  )}
                </Radio.Group>
              )}
            </Stack>
          </>
        )}

        <ModalFooter>
          <Button variant="default" onClick={onClose} disabled={apply.isPending}>
            <Trans>Cancel</Trans>
          </Button>
          <Button
            variant={deleting || (total > 0 && onDisk.after > onDisk.now) ? undefined : 'default'}
            disabled={!plan || !!problem || (total === 0 && !deleting) || isFetching}
            loading={apply.isPending}
            color={deleting ? 'var(--danger-fill)' : undefined}
            leftSection={deleting ? <IconTrash size={16} /> : undefined}
            onClick={deleting ? () => setAskDelete(true) : confirm}
          >
            {!plan || problem ? (
              <Trans>Relink</Trans>
            ) : total === 0 && deleting ? (
              <Plural value={emptied} one="Remove # file" other="Remove # files" />
            ) : total === 0 ? (
              <Trans>Nothing to relink</Trans>
            ) : deleting ? (
              <Plural value={total} one="Relink # chapter and remove" other="Relink # chapters and remove" />
            ) : (
              <Plural value={total} one="Relink # chapter" other="Relink # chapters" />
            )}
          </Button>
        </ModalFooter>
      </Stack>

      <ConfirmDialog
        opened={confirming}
        onClose={() => setAskDelete(false)}
        title={<Plural value={emptied} one="Move # file to the recycle bin?" other="Move # files to the recycle bin?" />}
        confirmLabel={
          total > 0 ? (
            <Plural value={emptied} one="Relink and remove # file" other="Relink and remove # files" />
          ) : (
            <Plural value={emptied} one="Remove # file" other="Remove # files" />
          )
        }
        loading={apply.isPending}
        onConfirm={confirm}
      >
        <Stack gap="sm">
          <div className="confirm-files">
            {superseded.map((f) => (
              <div key={f.relativePath} className="confirm-file">
                {f.relativePath}
              </div>
            ))}
          </div>
          <Text size="sm">
            <Plural
              value={emptied}
              one={`No chapter will read from it. It goes to the recycle bin (${emptiedSize}) and can be restored from Settings until the bin empties.`}
              other={`No chapter will read from them. They go to the recycle bin (${emptiedSize}) and can be restored from Settings until the bin empties.`}
            />
          </Text>
        </Stack>
      </ConfirmDialog>
    </Modal>
  )
}

function DiskBar({ label, onDisk, total }: { label: ReactNode; onDisk: number; total: number }) {
  const missing = total - onDisk
  return (
    <div className="relink-bar">
      <span>{label}</span>
      <ProgressBar kind="disk" value={onDisk} max={total} rest={missing} />
      <span className="relink-bar-figures">
        {onDisk > 0 && (
          <span data-tone="ok">
            <Trans>{onDisk} on disk</Trans>
          </span>
        )}
        {missing > 0 && (
          <span data-tone="warn">
            <Trans>{missing} missing</Trans>
          </span>
        )}
      </span>
    </div>
  )
}

function PlanRow({
  row,
  onToggle,
  renderLabel,
}: {
  row: Row
  onToggle: () => void
  renderLabel: (d: string | MessageDescriptor) => string
}) {
  const { t } = useLingui()
  const range = useRangeText(row.labels)
  const { fileCount } = row
  const name = row.fileName ?? plural(fileCount, { one: '# single file', other: '# single files' })
  const hint = row.basis ? BASIS_HINTS[row.basis] : undefined
  const basisLabel = row.basis
    ? row.basis === 'fileName' && fileCount > 1
      ? t`From their names`
      : renderLabel(BASIS_LABELS[row.basis] ?? row.basis)
    : null
  return (
    <div className={`relink-row ${row.excluded ? 'is-off' : ''}`}>
      <Checkbox size="xs" checked={!row.excluded} onChange={onToggle} aria-label={t`Trust ${name}`} />
      <Text size="sm" fw={600} c="var(--ink-hi)" truncate title={row.fileName ?? undefined}>
        {name}
      </Text>
      <Text size="sm">
        <Text span size="sm" fw={600} c="var(--ink-hi)">
          {range}
        </Text>{' '}
        <Text span size="sm" c="var(--ink-3)">
          {row.excluded ? (
            row.kind === 'volume' ? (
              <Trans>stay where they are</Trans>
            ) : (
              <Trans>stay missing</Trans>
            )
          ) : row.kind === 'volume' ? (
            <Plural value={row.labels.length} one="# chapter onto this volume" other="# chapters onto this volume" />
          ) : (
            <Plural value={row.labels.length} one="becomes readable" other="become readable" />
          )}
        </Text>
      </Text>
      {basisLabel ? (
        <Tooltip label={hint ? renderLabel(hint) : undefined} disabled={!hint} maw={280}>
          <Badge size="sm" variant="light" color={row.basis === 'estimated' || row.basis === 'existing' ? 'var(--neutral)' : 'var(--ok)'}>
            {basisLabel}
          </Badge>
        </Tooltip>
      ) : (
        <span />
      )}
    </div>
  )
}
