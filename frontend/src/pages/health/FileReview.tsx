import { Anchor, Button, Group, Image, Pagination, Select, SimpleGrid, Stack, Text } from '@mantine/core'
import { Fragment, useEffect, useRef, useState, type ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { msg, plural } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { Modal } from '../../components/ui/Modal'
import { DetailPane, type PaneAction, type PaneFact } from '../../components/ui/DetailPane'
import { Menu } from '../../components/ui/Menu'
import {
  IconColumns,
  IconBook,
  IconCloudDownload,
  IconDownload,
  IconEye,
  IconFileImport,
  IconLink,
  IconPhotoScan,
  IconRefresh,
  IconRowRemove,
  IconScan,
  IconTrash,
} from '../../lib/icons'
import { notifications } from '../../lib/toast'
import {
  useHealthAction,
  useHealthData,
  type Analysis,
  type FileDetail,
  type FileOperation,
  type HealthFile,
  type HealthFinding,
  type HealthOperation,
  type MatchCounterpart,
  type MoveEvidence,
  type UnlinkedMatch,
} from '../../api/health'
import { MetaList } from '../../components/ui/MetaList'
import { Panel } from '../../components/ui/Panel'
import { ModalHeading } from '../../components/ui/ModalShell'
import { ConfirmDialog } from '../../components/ui/ConfirmDialog'
import { Note } from '../../components/ui/Note'
import { MonoValue } from '../../components/ui/MonoValue'
import { StatusDot } from '../../components/ui/StatusDot'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { formatBytes, formatNumber } from '../../format'
import { useLabel } from '../../i18n-context'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { bytes, chapterSpan, COPY_ROLE, copyRole, DAMAGE, fileLabel, FINDING_LABEL, STATUS_LABEL, tone, type DeleteReport } from './shared'
import { MenuAction } from './parts'
import type { FileDetails } from './useFileDetails'

/** Select value standing for "no pinned source": let the series' priority order decide. */
const AUTOMATIC = 'automatic'

type Lead = 'duplicate' | 'missing' | 'damaged' | 'size' | 'unreadable'

/** Which answer the details open with: the most pressing finding that has one. */
function leadOf(detail: FileDetail): Lead | null {
  const open = new Set(detail.findings.filter((f) => f.state !== 'resolved').map((f) => f.kind))
  if (detail.copies.length > 1) return 'duplicate'
  if (detail.file.size < 0 && detail.file.chapterFileId) return 'missing'
  if (DAMAGE.some((k) => open.has(k))) return 'damaged'
  if (open.has('sizeMismatch')) return 'size'
  if (open.has('unreadable')) return 'unreadable'
  return null
}

const isPdf = (path: string) => path.toLowerCase().endsWith('.pdf')
const fileName = (path: string) => path.split(/[\\/]/).at(-1) ?? path

const MOVE_EVIDENCE: Record<MoveEvidence, MessageDescriptor> = {
  identical: msg`Same bytes as before`,
  samePages: msg`Same pages; only the metadata changed`,
  likely: msg`Same page count and nearly the same size`,
  nameOnly: msg`Only the file name matches`,
}

interface Request {
  path: string
  body?: unknown
  method?: string
}

/** What was asked for each file, so it goes on, and is there again, while others are looked at. */
function useFileWork() {
  const action = useHealthAction()
  const undo = useHealthAction()
  const [work, setWork] = useState<Record<number, { path: string; error?: string }>>({})
  const drop = (fileId: number) =>
    setWork((all) => Object.fromEntries(Object.entries(all).filter(([id]) => Number(id) !== fileId)))
  return {
    of: (fileId: number | null) => (fileId === null ? undefined : work[fileId]),
    dismiss: drop,
    undo: (request: Request) => undo.mutateAsync(request),
    run: async (fileId: number, request: Request, done?: (answer: unknown) => void) => {
      if (work[fileId] && work[fileId].error === undefined) return
      setWork((all) => ({ ...all, [fileId]: { path: request.path } }))
      try {
        const answer = await action.mutateAsync(request)
        drop(fileId)
        done?.(answer)
      } catch (error) {
        setWork((all) => ({ ...all, [fileId]: { path: request.path, error: error instanceof Error ? error.message : String(error) } }))
      }
    },
  }
}

type Question = 'relink' | 'clear' | 'spares' | 'self' | 'source' | 'compare' | 'pages'
const NO_FAILURES: DeleteReport['failures'] = []

/**
 * The details of one file beside the list: what is wrong with it, the way to put it right, and what Maki knows
 * about it. What needs more room than that, comparing two copies or looking at a page, opens a window.
 */
export function FileReview({ details }: { details: FileDetails }) {
  const { id, opened, ready, detail, map, known, moveOn: onSettled, openFile, openOperation } = details
  const { t } = useLingui()
  const renderLabel = useLabel()
  const work = useFileWork()
  const matchLabel = useMatchLabel()
  const data = ready ? detail.data : undefined
  // Everything asked about one file goes with it. By default the source is automatic: the reviewer usually
  // wants "get me a good copy", and picking a source by hand also turns off the fallback.
  const nothing = { id, question: null as Question | null, mapping: AUTOMATIC, failures: NO_FAILURES }
  const [asked, setAsked] = useState(nothing)
  if (asked.id !== id) setAsked(nothing)
  const ask = (question: Question | null) => setAsked((now) => ({ ...now, question }))
  const { question, mapping, failures } = asked

  const operation = useHealthData<FileOperation>(
    `/files/${id}/operation`,
    opened && ready && id !== null,
    (now) => (now?.operation ? 3000 : false),
    true,
  )
  const answered = operation.isPlaceholderData ? undefined : operation.data
  const running = answered?.operation ?? null
  // The file before it already said which series this is, when they share one.
  const before = operation.data?.series
  const series = map ?? answered?.series ?? (before && before.id === known?.seriesId ? before : undefined)
  // It ended while the panel was open: the file is another one now, or gone.
  const lastRunning = useRef<{ fileId: number | null; ran: boolean }>({ fileId: null, ran: false })
  const { refetch } = detail
  useEffect(() => {
    if (answered === undefined) return
    const { current } = lastRunning
    if (current.fileId === id && current.ran && running === null) void refetch()
    lastRunning.current = { fileId: id, ran: running !== null }
  }, [id, answered, running, refetch])

  const busy = work.of(id)
  const pending = (path: string) => busy !== undefined && busy.error === undefined && busy.path === path
  const say = (message: string) => notifications.show({ color: 'var(--ok)', message })
  const run = (request: Request, done?: (answer: unknown) => void) => {
    if (id !== null) void work.run(id, request, done)
  }
  /** Runs what puts the file right, says what it did, and lets the next one come. */
  const settle = (request: Request, message: string | ((answer: unknown) => string)) => {
    if (id === null) return
    void work.run(id, request, (answer) => {
      say(typeof message === 'string' ? message : message(answer))
      onSettled(id)
    })
  }

  const file = data?.file
  const lead = data ? leadOf(data) : null
  const span = data ? chapterSpan(data.chapters) : null
  const chapterCount = data?.chapters.length ?? 0
  const chapters = span ?? plural(chapterCount, { one: '# chapter', other: '# chapters' })
  const gone = (file?.size ?? 0) < 0
  const held = lead === 'missing' && !!data?.rootOffline
  const mapFile = map?.files.find((f) => f.id === id)
  const canFetch = !!data && data.mappings.length > 0 && chapterCount > 0 && !isPdf(data.file.relativePath)
  const noFetch = !data || canFetch
    ? undefined
    : isPdf(data.file.relativePath)
      ? t`A PDF cannot be fetched from a source again.`
      : chapterCount === 0
        ? t`No chapter reads from this file, so there is nothing to download in its place.`
        : t`No source is enabled for this series, so there is nowhere to download it from.`

  const rescan: PaneAction = {
    label: t`Rescan`,
    icon: IconRefresh,
    loading: pending('/scans'),
    onRun: () => run({ path: '/scans', body: { fileIds: [id], force: true } }),
  }
  const requestFrom = (sourceMappingId: number | null) =>
    run({ path: '/repairs', body: { fileId: id, version: file?.version, sourceMappingId } })
  const review = () =>
    run({ path: '/deletions/preview', body: { fileId: id, version: file?.version } }, (op) => {
      if (id !== null) openOperation((op as HealthOperation).id, id)
    })
  const removal: PaneAction = {
    label: gone ? t`Review record removal` : t`Review permanent deletion`,
    icon: gone ? IconRowRemove : IconTrash,
    danger: true,
    loading: pending('/deletions/preview'),
    onRun: review,
  }
  const clearRecord: PaneAction = { label: t`Clear the record`, danger: true, onRun: () => ask('clear') }

  /** What an archive that backs no chapter needs. */
  const unlinked = data?.match && !twinOnly(data) ? unlinkedPart(data.match) : null
  function unlinkedPart(match: UnlinkedMatch): { title: ReactNode; text: ReactNode; action?: PaneAction; second?: PaneAction } {
    const { seriesId, seriesTitle, counterparts, recognized } = match
    const count = match.chapters.length
    const { label, lower } = matchLabel(match)
    const compare: PaneAction = { label: t`Compare the two`, icon: IconColumns, onRun: () => ask('compare') }
    const importable = seriesId != null && count > 0 && counterparts.length === 0
    return {
      title: <Trans>Not linked to any chapter</Trans>,
      text: (
        <Stack gap={6}>
          {seriesId != null && (
            <div>
              {count > 0 ? (
                <Trans>
                  Sits in{' '}
                  <Anchor component={Link} to={`/series/${seriesId}`} inherit>
                    {seriesTitle}
                  </Anchor>{' '}
                  and parses to <Plural value={count} one="1 chapter" other="# chapters" /> in it.
                </Trans>
              ) : (
                <Trans>
                  Sits in{' '}
                  <Anchor component={Link} to={`/series/${seriesId}`} inherit>
                    {seriesTitle}
                  </Anchor>
                  .
                </Trans>
              )}
            </div>
          )}
          <div>
            {!recognized ? (
              <Trans>
                The file name carries no chapter or volume number, so nothing can be matched to it. Rename it to
                the library's naming format and rescan, or link it by hand from the series' Files tab.
              </Trans>
            ) : seriesId == null ? (
              <Trans>
                This archive is not inside any series folder in its root, so there is no series to import it into.
                Move it into the right folder and rescan, or use the Import page to bring in the folder it lives in.
              </Trans>
            ) : count === 0 ? (
              <Trans>
                {seriesTitle} has no {lower}. Refresh the series so the chapter exists, then import this
                archive.
              </Trans>
            ) : importable ? (
              <Trans>
                No other file backs {lower}. Nothing has to be compared: importing adopts this archive and
                links it to the chapter.
              </Trans>
            ) : (
              <Trans>
                {label} already has a file. Compare the two before deciding: importing this archive links it
                alongside the existing one, it does not replace it. To swap them, delete the file you do not want
                first.
              </Trans>
            )}
          </div>
          {importable && (
            <div>
              <Trans>
                Import runs the ordinary rescan on {seriesTitle}, so any other new archive in that folder is
                adopted at the same time.
              </Trans>
            </div>
          )}
        </Stack>
      ),
      action: importable
        ? {
            label: t`Import this archive`,
            icon: IconFileImport,
            loading: pending('/imports'),
            onRun: () =>
              settle({ path: '/imports', body: { fileIds: [id] } }, (answer) => {
                const { linked = 0 } = answer as { linked?: number }
                return plural(linked, { one: 'Imported # archive', other: 'Imported # archives' })
              }),
          }
        : counterparts.length > 0
          ? compare
          : rescan,
      second: counterparts.length > 0 ? removal : undefined,
    }
  }

  const part = data ? body(data) : undefined
  function body(detail: FileDetail): { title: ReactNode; text?: ReactNode; action?: PaneAction; second?: PaneAction; more?: PaneAction[] } {
    const { moved, mappings, copies, relinkTo, analysis, findings, recordSize } = detail
    if (running) {
      const { done, total, status, kind } = running
      const gone = detail.file.size < 0
      const open: PaneAction = {
        label: kind === 'delete' ? t`Open the review` : t`Review the new copy`,
        icon: IconEye,
        onRun: () => id !== null && openOperation(running.id, id),
      }
      if (status === 'review')
        return kind === 'delete'
          ? { title: <Trans>A deletion is waiting for your answer</Trans>, action: open }
          : {
              title: <Trans>A new copy is ready</Trans>,
              text: gone ? (
                <Trans>
                  It didn't go in by itself, because the pages may not match somebody's bookmark or open page, or
                  because the copy has a problem.
                </Trans>
              ) : (
                <Trans>Look at it before it takes this file's place. Until then nothing changes.</Trans>
              ),
              action: open,
            }
      return kind === 'delete' || status !== 'downloading'
        ? { title: <Trans>Maki is working on this file</Trans>, action: { ...open, label: t`Show progress` } }
        : {
            title: <Trans>A new copy is being downloaded</Trans>,
            text: gone ? (
              <Trans>
                {done} of <Plural value={total} one="# chapter has arrived" other="# chapters have arrived" />. The new
                copy goes in by itself.
              </Trans>
            ) : (
              <Trans>
                {done} of <Plural value={total} one="# chapter has arrived" other="# chapters have arrived" />. This file
                stays until you approve the new one.
              </Trans>
            ),
            action: { ...open, label: t`Show progress` },
          }
    }
    if (lead === 'duplicate') {
      const self = copies.find((c) => c.id === detail.file.id)
      const selfSpare = self?.spare ?? false
      const spareCount = selfSpare ? 1 : copies.filter((c) => c.spare).length
      return {
        title: (
          <Plural value={copies.length} one="# identical copy" other="# identical copies" />
        ),
        text: (
          <>
            {selfSpare ? (
              <Trans>
                This file is byte for byte the same as the copy marked Keep, and no chapter reads from it. Deleting it
                loses nothing.
              </Trans>
            ) : spareCount > 0 ? (
              <Plural
                value={spareCount}
                one="One other file is byte for byte the same as this one, and no chapter reads from it. Deleting it loses nothing."
                other="# other files are byte for byte the same as this one, and no chapter reads from them. Deleting them loses nothing."
              />
            ) : copies.every((c) => c.kept) ? (
              <Trans>
                Every copy backs chapters of its own, so deleting any of them takes the file away from those chapters.
                Open a copy to compare it before deciding.
              </Trans>
            ) : (
              <Trans>The other copy is no longer on disk. Open it to clear its record.</Trans>
            )}
            <Copies detail={detail} openFile={openFile} />
            {failures.length > 0 && (
              <Note tone="danger" role="alert" mt>
                {failures.map((failure) => (
                  <Text key={failure.id} size="xs" className="health-breaks">
                    {failure.relativePath}: {failure.message}
                  </Text>
                ))}
              </Note>
            )}
          </>
        ),
        action:
          spareCount > 0
            ? {
                label: selfSpare
                  ? t`Delete this copy`
                  : plural(spareCount, { one: 'Delete the spare copy', other: 'Delete # spare copies' }),
                icon: IconTrash,
                danger: true,
                onRun: () => ask('spares'),
              }
            : undefined,
        more:
          self?.kept && relinkTo
            ? [{ label: t`Keep the other copy and delete this one instead`, icon: IconTrash, danger: true, onRun: () => ask('self') }]
            : [],
      }
    }
    if (held)
      return {
        title: <Trans>File is on hold</Trans>,
        text: <Trans>Its library folder is offline, so Maki can't tell if the file is really gone.</Trans>,
        action: {
          label: t`Check again`,
          icon: IconRefresh,
          loading: pending('/refresh'),
          onRun: () => run({ path: '/refresh', body: {} }),
        },
      }
    if (lead === 'missing') {
      const weak = moved?.evidence === 'nameOnly'
      const again: PaneAction = {
        label: t`Download it again`,
        icon: IconDownload,
        reason: noFetch,
        loading: pending('/repairs'),
        onRun: () => requestFrom(null),
      }
      return {
        title: <Trans>File is gone from disk</Trans>,
        text: (
          <>
            {plural(chapterCount, {
              one: `${chapters} still reads from this file, so it shows as downloaded but cannot be opened.`,
              other: `${chapters} still read from this file, so they show as downloaded but cannot be opened.`,
            })}
            {moved && (
              <ul className="health-copies health-pane-copies">
                <li className="health-copy" data-this>
                  <div className="health-pane-copy-head">
                    <span className="health-copy-role" data-role={weak ? 'spare' : 'keep'}>
                      {weak ? <Trans>Possible match</Trans> : <Trans>Found</Trans>}
                    </span>
                    <Button size="compact-xs" variant="subtle" onClick={() => openFile(moved.targetId)}>
                      <Trans>Open</Trans>
                    </Button>
                  </div>
                  <MonoValue value={moved.targetPath} copy wrap />
                  <MetaList
                    items={[
                      renderLabel(MOVE_EVIDENCE[moved.evidence]),
                      <Plural key="pages" value={moved.targetPages} one="# page" other="# pages" />,
                      bytes(moved.targetSize, t`Missing`),
                    ]}
                  />
                </li>
              </ul>
            )}
          </>
        ),
        action: moved
          ? {
              label: t`Relink to this file`,
              icon: IconLink,
              loading: pending('/moves'),
              onRun: () => (weak ? ask('relink') : relink(detail)),
            }
          : again,
        second: moved ? again : clearRecord,
        more: moved ? [clearRecord] : [],
      }
    }
    if (lead === 'damaged') {
      const problems = findings.filter((f) => f.state !== 'resolved' && DAMAGE.includes(f.kind))
      return {
        title: <Trans>Archive is damaged</Trans>,
        text: (
          <Stack gap={6}>
            {problems.map((p) => (
              <div key={p.id}>{p.message}</div>
            ))}
            <div>
              {isPdf(detail.file.relativePath) ? (
                <Trans>
                  A PDF was placed as it is, so there is no source to fetch it from again. Replace the file by hand, or
                  delete it through a review.
                </Trans>
              ) : chapterCount === 0 ? (
                <Trans>No chapter reads from this file, so there is nothing to download in its place.</Trans>
              ) : analysis.verified ? (
                <Trans>
                  A new copy is downloaded from the series' sources and shown to you before it replaces this one.
                </Trans>
              ) : (
                <Trans>
                  This file has only been indexed. It is read in full first, and a new copy is only downloaded if that
                  read confirms the damage.
                </Trans>
              )}
            </div>
          </Stack>
        ),
        action:
          chapterCount === 0 || isPdf(detail.file.relativePath)
            ? undefined
            : {
                label: t`Get a new copy`,
                icon: IconDownload,
                reason: noFetch,
                loading: pending('/repairs/auto'),
                onRun: () =>
                  run({ path: '/repairs/auto', body: { fileId: id, version: detail.file.version } }, (answer) => {
                    if ((answer as { state: 'clean' | 'requested' }).state !== 'clean' || id === null) return
                    say(t`Read every page: nothing is wrong with this file after all.`)
                    onSettled(id)
                  }),
              },
        second: removal,
      }
    }
    if (lead === 'size') {
      const recorded = recordSize == null ? t`Unknown` : formatBytes(recordSize)
      const onDisk = bytes(detail.file.size, t`Missing`)
      return {
        title: <Trans>File changed outside Maki</Trans>,
        text: (
          <Trans>
            Maki's record says {recorded}, the file on disk is {onDisk}. Usually a tagger or another library tool
            rewrote its metadata. Updating the record makes Maki measure the file again; the file itself is not
            touched.
          </Trans>
        ),
        action: {
          label: t`Update the record`,
          icon: IconRefresh,
          loading: pending('/records/refresh'),
          onRun: () => settle({ path: '/records/refresh', body: { fileIds: [id] } }, t`Maki's record now matches the file on disk.`),
        },
      }
    }
    if (lead === 'unreadable')
      return {
        title: <Trans>Maki cannot open this file</Trans>,
        text: (
          <Stack gap={6}>
            <div>{findings.find((f) => f.kind === 'unreadable' && f.state !== 'resolved')?.message}</div>
            <div>
              <Trans>
                The file is there but could not be read. Check that the account Maki runs as can read it, and that the
                drive or share it is on is mounted, then rescan.
              </Trans>
            </div>
          </Stack>
        ),
        action: rescan,
      }
    if (unlinked) return unlinked
    return { title: <Trans>Nothing is wrong with this file</Trans>, action: mappings.length > 0 ? undefined : rescan }
  }

  function relink({ file, moved }: FileDetail) {
    if (!moved) return
    const { targetPath } = moved
    ask(null)
    settle(
      {
        path: '/moves',
        body: {
          fileId: file.id,
          version: file.version,
          targetId: moved.targetId,
          targetVersion: moved.targetVersion,
          allowWeak: moved.evidence === 'nameOnly',
        },
      },
      plural(chapterCount, {
        one: `Relinked. ${chapters} reads from ${targetPath} again.`,
        other: `Relinked. ${chapters} read from ${targetPath} again.`,
      }),
    )
  }

  const verify: PaneAction = {
    label: t`Verify this file`,
    icon: IconPhotoScan,
    onRun: () => run({ path: '/scans', body: { fileIds: [id], force: true, verify: true } }),
  }
  const shown = [part?.action?.label, part?.second?.label]
  const others: PaneAction[] = data
    ? [
        ...(part?.more ?? []),
        // The folder is away or something is under way: every fix would be refused.
        ...(held || running
          ? []
          : [
              { label: t`Choose a source`, icon: IconCloudDownload, reason: noFetch, onRun: () => ask('source') },
              ...(data.match?.counterparts.length && lead ? [{ label: t`Compare the two`, icon: IconColumns, onRun: () => ask('compare') }] : []),
            ]),
        ...(!gone && data.file.contentHash && data.analysis.pages.length > 0
          ? [{ label: t`Look at its pages`, icon: IconEye, onRun: () => ask('pages') }]
          : []),
        { ...rescan, icon: IconScan },
        ...(data.analysis.verified ? [] : [verify]),
        ...(held || running ? [] : [removal]),
      ].filter((action) => !shown.includes(action.label))
    : []

  const setState = (finding: HealthFinding, state: string) => {
    if (id === null || !data) return
    const request = (to: string) => ({ path: `/findings/${finding.id}`, method: 'PUT', body: { version: finding.version, state: to } })
    const before = finding.state
    void work.run(id, request(state), () => {
      if (state === 'open') return
      notifications.undo({
        name: series?.title ?? fileName(data.file.relativePath),
        did: state === 'ignored' ? t`Finding ignored for this version` : t`Finding acknowledged`,
        cover: series?.coverUrl,
        // The toast says so when this fails. The details may show another file by then.
        onUndo: () => work.undo(request(before)),
      })
      if (!data.findings.some((f) => f.id !== finding.id && f.state === 'open')) onSettled(id)
    })
  }

  const seriesId = series?.id ?? data?.file.seriesId ?? data?.match?.seriesId
  const path = data?.file.relativePath ?? mapFile?.relativePath ?? known?.relativePath
  return (
    <>
      <DetailPane
        ref={details.pane}
        opened={opened}
        itemKey={id}
        label={t`File details`}
        onClose={details.close}
        returnFocus={details.returnFocus}
        head={{
          cover: series ? (series.coverUrl ?? null) : undefined,
          title: series?.title ?? data?.match?.seriesTitle ?? (path && fileName(path)),
          line: span ?? (mapFile && fileLabel(mapFile)) ?? (series && path ? fileName(path) : undefined),
          to: seriesId != null ? `/series/${seriesId}` : undefined,
        }}
        loading={!data && !(detail.error && ready)}
        failed={
          !data && detail.error && ready
            ? { title: t`Couldn't load this file`, error: detail.error, onRetry: detail.refetch, retrying: detail.isFetching }
            : undefined
        }
        lead={
          part && {
            title: part.title,
            text: (
              <>
                {part.text}
                {busy?.error && (
                  <Note tone="danger" role="alert" mt closeLabel={t`Dismiss`} onClose={() => id !== null && work.dismiss(id)}>
                    {busy.error}
                  </Note>
                )}
              </>
            ),
            action: part.action,
            second: part.second,
            menu: (
              <>
                {others.map((action) => (
                  <MenuAction key={action.label} action={action} />
                ))}
                <Menu.Divider />
                {seriesId != null && (
                  <Menu.Item component={Link} to={`/series/${seriesId}`} leftSection={<IconBook size={16} />}>
                    <Trans>Open series</Trans>
                  </Menu.Item>
                )}
                {!data?.file.chapterFileId && (
                  <Menu.Item component={Link} to="/import" leftSection={<IconFileImport size={16} />}>
                    <Trans>Import page</Trans>
                  </Menu.Item>
                )}
              </>
            ),
          }
        }
        facts={data && facts(data)}
        foot={{ at: details.at, total: details.total, onStep: details.step, previous: t`Previous file`, next: t`Next file` }}
      >
        {unlinked && lead && !running && (
          <>
            <div className="detail-pane-lead-title">{unlinked.title}</div>
            <div className="detail-pane-lead-text">{unlinked.text}</div>
            {unlinked.action && unlinked.action.label !== rescan.label && (
              <div className="detail-pane-actions">
                <Button
                  size="xs"
                  variant="default"
                  leftSection={unlinked.action.icon && <unlinked.action.icon size={16} />}
                  loading={unlinked.action.loading}
                  onClick={unlinked.action.onRun}
                >
                  {unlinked.action.label}
                </Button>
              </div>
            )}
          </>
        )}
      </DetailPane>
      {data && (
        <Questions
          detail={data}
          question={opened ? question : null}
          chapters={chapters}
          loading={busy !== undefined && busy.error === undefined}
          mapping={mapping}
          setMapping={(value) => setAsked((now) => ({ ...now, mapping: value }))}
          close={() => ask(null)}
          openFile={(other) => {
            ask(null)
            openFile(other)
          }}
          onRelink={() => relink(data)}
          onRequest={() => {
            ask(null)
            requestFrom(mapping === AUTOMATIC ? null : Number(mapping))
          }}
          onClear={() => {
            ask(null)
            settle({ path: '/deletions', body: { fileId: data.file.id, version: data.file.version, confirmed: true } }, t`Cleared the record`)
          }}
          onDeleteSelf={() => {
            const relinkPath = data.relinkTo?.relativePath ?? ''
            ask(null)
            settle(
              { path: '/deletions', body: { fileId: data.file.id, version: data.file.version, confirmed: true } },
              t`Deleted this copy. Its chapters now read from ${relinkPath}.`,
            )
          }}
          onDeleteSpares={() => {
            const spares = sparesOf(data)
            ask(null)
            if (spares.length === 1) {
              const [only] = spares
              settle(
                { path: '/deletions', body: { fileId: only.id, version: only.version, confirmed: true, spare: true } },
                t`Deleted the spare copy`,
              )
              return
            }
            run(
              {
                path: '/deletions/bulk',
                body: { files: spares.map((c) => ({ fileId: c.id, version: c.version })), confirmed: true, spares: true },
              },
              (answer) => {
                const { deleted, failures } = answer as DeleteReport
                if (failures.length > 0) {
                  setAsked((now) => (now.id === data.file.id ? { ...now, failures } : now))
                  return
                }
                say(plural(deleted, { one: 'Deleted # spare copy', other: 'Deleted # spare copies' }))
                onSettled(data.file.id)
              },
            )
          }}
        />
      )}
    </>
  )

  function facts({ file, analysis, findings, recordSize, recordPages }: FileDetail): PaneFact[] {
    const pages = analysis.pages.length
    const measures = (size: number, count: number | null) => (
      <MetaList
        inline
        items={[bytes(size, t`Missing`), count ? <Plural key="pages" value={count} one="# page" other="# pages" /> : null]}
      />
    )
    return [
      { label: t`File`, path: file.relativePath },
      { label: t`On disk`, value: measures(file.size, pages) },
      ...(recordSize != null ? [{ label: t`Record says`, value: measures(recordSize, recordPages) }] : []),
      {
        label: t`Chapters`,
        value: span ?? (data?.chapters.map((c) => c.title ?? c.id).join(', ') || <Trans>None linked</Trans>),
      },
      ...(findings.length > 0
        ? [
            {
              label: t`Findings`,
              value: (
                <ul className="health-pane-findings">
                  {findings.map((f) => (
                    <li key={f.id}>
                      <Group gap={8}>
                        <StatusDot tone={tone(f.severity)}>{renderLabel(FINDING_LABEL[f.kind] ?? f.kind)}</StatusDot>
                        <Text size="xs" c="var(--ink-4)">
                          {renderLabel(STATUS_LABEL[f.state] ?? f.state)}
                        </Text>
                      </Group>
                      <div>{f.message}</div>
                      <Group className="health-pane-answers" gap={0}>
                        {['acknowledged', 'ignored', 'open']
                          .filter((state) => state !== f.state)
                          .map((state) => (
                            <Button key={state} size="compact-xs" variant="subtle" onClick={() => setState(f, state)}>
                              {state === 'open' ? (
                                <Trans>Reopen</Trans>
                              ) : state === 'ignored' ? (
                                <Trans>Ignore this version</Trans>
                              ) : (
                                <Trans>Acknowledge</Trans>
                              )}
                            </Button>
                          ))}
                      </Group>
                    </li>
                  ))}
                </ul>
              ),
            },
          ]
        : []),
      {
        label: t`Checked`,
        value: (
          <>
            <MetaList
              inline
              items={[
                file.analyzedAt ? <TimeAgo key="at" value={file.analyzedAt} /> : t`Not analyzed`,
                analysis.status === 'complete' && !analysis.verified
                  ? t`Scanned, not read in full`
                  : renderLabel(STATUS_LABEL[analysis.status] ?? analysis.status),
                analysis.verified ? <Trans key="read">contents read</Trans> : null,
              ]}
            />
            {analysis.problems
              .filter((p) => p.kind === 'incomplete')
              .map((p, i) => (
                <div key={i} className="health-pane-hint">
                  {p.message}
                </div>
              ))}
            {!analysis.verified && !gone && (
              <div className="health-pane-hint">
                <Trans>Not verified yet. Replacing or deleting this file needs a verify first.</Trans>
              </div>
            )}
          </>
        ),
      },
      {
        label: 'SHA-256',
        value: file.contentHash ? <MonoValue value={file.contentHash} copy /> : <Trans>Unavailable</Trans>,
      },
    ]
  }
}

/** The file it would compete with is this file's own twin, so comparing the two only repeats the copies. */
function twinOnly({ copies, match, file }: FileDetail) {
  const counterparts = match?.counterparts ?? []
  return copies.length > 1 && counterparts.length > 0 && counterparts.every((c) => c.contentHash === file.contentHash)
}

function sparesOf({ copies, file }: FileDetail) {
  const self = copies.find((c) => c.id === file.id)
  return self?.spare ? [self] : copies.filter((c) => c.spare)
}

/** What an archive is by its name, alone and in the middle of a sentence: lowercasing a translation is wrong in some languages. */
function useMatchLabel() {
  const { t } = useLingui()
  return ({ labelKind, number, volumeEnd }: UnlinkedMatch) =>
    labelKind === 'chapter'
      ? { label: t`Chapter ${number}`, lower: t`chapter ${number}` }
      : labelKind === 'volumes'
        ? { label: t`Volumes ${number}-${volumeEnd}`, lower: t`volumes ${number}-${volumeEnd}` }
        : labelKind === 'volume'
          ? { label: t`Volume ${number}`, lower: t`volume ${number}` }
          : { label: t`Unrecognized name`, lower: t`unrecognized name` }
}

/** Byte-identical copies of the file: which one stays is said first, by the label before each path. */
function Copies({ detail, openFile }: { detail: FileDetail; openFile: (id: number) => void }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { copies, file } = detail
  const self = copies.find((c) => c.id === file.id)
  return (
    <ul className="health-copies health-pane-copies">
      {copies.map((copy) => {
        const role = copyRole(copy)
        const isThis = copy.id === file.id
        const reads = chapterSpan(copy.chapters) ?? String(copy.chapters.length)
        return (
          <li key={copy.id} className="health-copy" data-this={isThis || undefined}>
            <div className="health-pane-copy-head">
              <span className="health-copy-role" data-role={role}>
                {renderLabel(COPY_ROLE[role])}
              </span>
              {isThis ? (
                <Text size="xs" c="var(--ink-4)">
                  <Trans>This file</Trans>
                </Text>
              ) : (
                <Button size="compact-xs" variant="subtle" onClick={() => openFile(copy.id)}>
                  <Trans>Open</Trans>
                </Button>
              )}
            </div>
            <MonoValue value={copy.relativePath} copy wrap />
            <MetaList
              items={[
                copy.missing ? (
                  <Trans key="disk">Gone from disk</Trans>
                ) : copy.chapters.length > 0 ? (
                  <Trans key="reads">Chapters read from it: {reads}</Trans>
                ) : (
                  <Trans key="reads">No chapter reads from it</Trans>
                ),
                copy.rootPath && copy.rootPath !== self?.rootPath ? copy.rootPath : null,
                copy.missing ? null : bytes(copy.size, t`Missing`),
              ]}
            />
          </li>
        )
      })}
    </ul>
  )
}

/** What the panel asks before it acts, and the windows for what doesn't fit in it. */
function Questions({
  detail,
  question,
  chapters: span,
  loading,
  mapping,
  setMapping,
  close,
  openFile,
  onRelink,
  onRequest,
  onClear,
  onDeleteSelf,
  onDeleteSpares,
}: {
  detail: FileDetail
  question: Question | null
  chapters: string
  loading: boolean
  mapping: string
  setMapping: (value: string) => void
  close: () => void
  openFile: (id: number) => void
  onRelink: () => void
  onRequest: () => void
  onClear: () => void
  onDeleteSelf: () => void
  onDeleteSpares: () => void
}) {
  const { t } = useLingui()
  const { file, analysis, chapters, mappings, moved, copies, relinkTo, match } = detail
  const targetPath = moved?.targetPath ?? ''
  const relinkPath = relinkTo?.relativePath ?? ''
  const selfSpare = copies.find((c) => c.id === file.id)?.spare ?? false
  const spareCount = sparesOf(detail).length
  const sourceNames = mappings.map((m) => m.sourceName).join(', ') || t`the series' sources`

  return (
    <>
      <ConfirmDialog
        opened={question === 'relink'}
        onClose={close}
        tone="default"
        icon={IconLink}
        title={t`Relink ${span} to this file?`}
        confirmLabel={t`Relink ${span}`}
        loading={loading}
        onConfirm={onRelink}
      >
        <Trans>
          Only the name matches, so open the file and check it is the same chapter first. Relinking points {span}{' '}
          at {targetPath}.
        </Trans>
      </ConfirmDialog>
      <ConfirmDialog
        opened={question === 'clear'}
        onClose={close}
        title={t`Clear the record for ${span}?`}
        confirmLabel={t`Clear the record`}
        loading={loading}
        onConfirm={onClear}
      >
        {chapters.some((c) => c.wanted)
          ? plural(chapters.length, {
              one: `${span} will show as not downloaded. It is still wanted, so automation may download it again. This can't be undone.`,
              other: `${span} will show as not downloaded. They are still wanted, so automation may download them again. This can't be undone.`,
            })
          : plural(chapters.length, {
              one: `${span} will show as not downloaded, and nothing downloads it again on its own. This can't be undone.`,
              other: `${span} will show as not downloaded, and nothing downloads them again on its own. This can't be undone.`,
            })}
      </ConfirmDialog>
      <ConfirmDialog
        opened={question === 'spares'}
        onClose={close}
        title={
          selfSpare ? (
            <Trans>Delete this spare copy?</Trans>
          ) : (
            <Plural value={spareCount} one="Delete the spare copy?" other="Delete # spare copies?" />
          )
        }
        confirmLabel={
          selfSpare ? (
            <Trans>Delete this copy</Trans>
          ) : (
            <Plural value={spareCount} one="Delete spare copy" other="Delete # spare copies" />
          )
        }
        loading={loading}
        onConfirm={onDeleteSpares}
      >
        {selfSpare ? (
          <Trans>The kept copy stays and no chapter changes. This can't be undone.</Trans>
        ) : (
          <Trans>This file stays and no chapter changes. This can't be undone.</Trans>
        )}
      </ConfirmDialog>
      <ConfirmDialog
        opened={question === 'self'}
        onClose={close}
        title={<Trans>Delete this copy?</Trans>}
        confirmLabel={<Trans>Delete this copy</Trans>}
        loading={loading}
        onConfirm={onDeleteSelf}
      >
        {plural(chapters.length, {
          one: `${span} then reads from ${relinkPath}, so nothing becomes unavailable. This can't be undone.`,
          other: `${span} then read from ${relinkPath}, so nothing becomes unavailable. This can't be undone.`,
        })}
      </ConfirmDialog>
      <ConfirmDialog
        opened={question === 'source'}
        onClose={close}
        tone="default"
        icon={IconCloudDownload}
        title={t`Request replacement`}
        confirmLabel={file.size < 0 ? <Trans>Download it again</Trans> : <Trans>Download candidate for review</Trans>}
        loading={loading}
        dirty={false}
        onConfirm={onRequest}
      >
        <Stack gap="sm">
          <Select
            aria-label={t`Source`}
            allowDeselect={false}
            value={mapping}
            onChange={(value) => setMapping(value ?? AUTOMATIC)}
            data={[
              { value: AUTOMATIC, label: t`Automatic (source priority)` },
              ...mappings.map((m) => {
                const { sourceName, priority } = m
                return { value: String(m.id), label: t`${sourceName} (priority ${priority})` }
              }),
            ]}
          />
          <Text size="sm" c="var(--ink-3)">
            {mapping === AUTOMATIC ? (
              <Trans>Tries {sourceNames} in priority order. Choosing one source pins it, with no fallback.</Trans>
            ) : (
              <Trans>
                Only this source is tried. Nothing falls back to another one, so the request fails rather
                than fetching from somewhere you did not pick.
              </Trans>
            )}
          </Text>
          <Text size="sm" c="var(--ink-3)">
            {file.size < 0 ? (
              <Trans>
                All chapters sharing this archive must have a candidate. The new copy goes in by itself, unless
                somebody has a bookmark or an open page in the chapter.
              </Trans>
            ) : (
              <Trans>
                All chapters sharing this archive must have a candidate. The original stays in place until
                you approve application.
              </Trans>
            )}
          </Text>
        </Stack>
      </ConfirmDialog>
      <Modal
        opened={question === 'compare'}
        onClose={close}
        title={<ModalHeading title={t`Compare the two`} />}
        size={MODAL_SIZE.xwide}
        phone="full"
      >
        <Stack gap="md">
          {match?.counterparts.map((counterpart) => (
            <CompareArchives
              key={counterpart.chapterFileId}
              file={file}
              analysis={analysis}
              counterpart={counterpart}
              openFile={openFile}
            />
          ))}
        </Stack>
      </Modal>
      <Modal
        opened={question === 'pages'}
        onClose={close}
        title={<ModalHeading title={fileName(file.relativePath)} />}
        size={MODAL_SIZE.xwide}
        phone="full"
      >
        <Pages file={file} count={analysis.pages.length} />
      </Modal>
    </>
  )
}

/** One page of the archive at a time, as large as the window lets it be. */
function Pages({ file, count }: { file: HealthFile; count: number }) {
  const { t } = useLingui()
  const [page, setPage] = useState(1)
  return (
    <Stack align="center">
      <Image
        src={`/api/v1/health/files/${file.id}/pages/${page - 1}?version=${file.version}`}
        alt={t`Page ${page}`}
        fit="contain"
        className="health-page-preview health-page-large"
      />
      <Pagination value={page} onChange={setPage} total={count} siblings={1} size="sm" />
    </Stack>
  )
}

/** This archive against the one already linked, same rows, plus a page-by-page flip through both. */
function CompareArchives({
  file,
  analysis,
  counterpart,
  openFile,
}: {
  file: HealthFile
  analysis: Analysis
  counterpart: MatchCounterpart
  openFile: (id: number) => void
}) {
  const { t } = useLingui()
  const [page, setPage] = useState(1)
  const pages = Math.max(analysis.pages.length, counterpart.pages)
  // Page previews are served per inventoried archive and verified against its recorded hash, so a
  // rival file that was never scanned can be described but not shown.
  const comparable = counterpart.healthFileId != null && counterpart.version != null && pages > 0

  const height = analysis.pages.reduce((sum, p) => sum + p.height, 0)
  // Two releases of the same long-strip chapter agree on how tall the strip is and disagree on how
  // many slices it was cut into, so a page-count mismatch alone means nothing there.
  const strip = analysis.pages.some((p) => p.height > p.width * 2)
  const heights = height > 0 && counterpart.pixelHeight > 0
  const drift = heights ? Math.abs(height - counterpart.pixelHeight) / Math.max(height, counterpart.pixelHeight) : 1
  const driftPercent = Math.round(drift * 100)

  // `id` is what React keys off. The label beside it is translated, and a language switch would
  // otherwise change every key and remount the whole table.
  const rows: { id: string; label: string; mine: string; theirs: string }[] = [
    { id: 'path', label: t`Path`, mine: file.relativePath, theirs: counterpart.relativePath },
    {
      id: 'size',
      label: t`Size`,
      mine: bytes(file.size, t`Missing`),
      theirs: bytes(counterpart.size, t`Missing`),
    },
    {
      id: 'pages',
      label: t`Pages`,
      mine: String(analysis.pages.length),
      theirs: counterpart.healthFileId == null ? t`Not scanned` : String(counterpart.pages),
    },
    {
      id: 'height',
      label: t`Stacked height`,
      mine: height > 0 ? `${formatNumber(height)} px` : t`Unknown`,
      theirs: counterpart.pixelHeight > 0 ? `${formatNumber(counterpart.pixelHeight)} px` : t`Unknown`,
    },
    { id: 'analysis', label: t`Analysis`, mine: analysis.status, theirs: counterpart.status ?? t`Not scanned` },
    { id: 'source', label: t`Source`, mine: t`Not imported`, theirs: counterpart.sourceName || t`Unknown` },
    {
      id: 'hash',
      label: 'SHA-256',
      mine: file.contentHash?.slice(0, 16) ?? t`Unavailable`,
      theirs: counterpart.contentHash?.slice(0, 16) ?? t`Unavailable`,
    },
  ]

  return (
    <Panel p="md">
      <div className="health-compare">
        <div />
        <Text size="xs" fw={600} c="var(--ink-4)">
          <Trans>This archive</Trans>
        </Text>
        <Text size="xs" fw={600} c="var(--ink-4)">
          <Trans>Linked file</Trans>
        </Text>
        {rows.map(({ id, label, mine, theirs }) => (
          <Fragment key={id}>
            <Text size="xs" c="var(--ink-4)">
              {label}
            </Text>
            <Text size="sm" c="var(--ink-2)" style={{ overflowWrap: 'anywhere' }}>
              {mine}
            </Text>
            <Text size="sm" c="var(--ink-2)" style={{ overflowWrap: 'anywhere' }}>
              {theirs}
            </Text>
          </Fragment>
        ))}
      </div>

      {counterpart.contentHash != null && counterpart.contentHash === file.contentHash && (
        <Note tone="warn" mt>
          <Trans>Byte-identical to the linked file. Importing gains nothing; delete one of them.</Trans>
        </Note>
      )}

      {strip && analysis.pages.length !== counterpart.pages && (
        <Note tone="neutral" mt>
          {heights ? (
            drift <= 0.02 ? (
              <Trans>
                These are long-strip pages and the two releases cut them at different points, so page {page} on
                the left is not page {page} on the right. Stacked height is the comparable number: the two are
                within 2% of each other, so they almost certainly hold the same content.
              </Trans>
            ) : (
              <Trans>
                These are long-strip pages and the two releases cut them at different points, so page {page} on
                the left is not page {page} on the right. Stacked height is the comparable number: they differ
                by {driftPercent}%, so one of them is missing or gaining content.
              </Trans>
            )
          ) : (
            <Trans>
              These are long-strip pages and the two releases cut them at different points, so page {page} on
              the left is not page {page} on the right. Stacked height is the comparable number: one of them
              has not been scanned, so it cannot be measured yet.
            </Trans>
          )}
        </Note>
      )}

      {comparable ? (
        <>
          <SimpleGrid cols={{ base: 1, sm: 2 }} mt="md">
            {[
              { id: file.id, version: file.version, total: analysis.pages.length, alt: t`This archive` },
              {
                id: counterpart.healthFileId!,
                version: counterpart.version!,
                total: counterpart.pages,
                alt: t`Linked file`,
              },
            ].map((side) => {
              const { id: sideId, version: sideVersion, total, alt } = side
              return page <= total ? (
                <Image
                  key={sideId}
                  src={`/api/v1/health/files/${sideId}/pages/${page - 1}?version=${sideVersion}`}
                  alt={t`${alt}, page ${page}`}
                  h={300}
                  fit="contain"
                  className="health-page-preview"
                />
              ) : (
                <Text key={sideId} size="sm" c="var(--ink-4)" ta="center">
                  <Trans>
                    {alt} has no page {page}
                  </Trans>
                </Text>
              )
            })}
          </SimpleGrid>
          <Group justify="space-between" mt="md">
            <Pagination value={page} onChange={setPage} total={pages} siblings={1} size="sm" />
            {counterpart.healthFileId != null && (
              <Button size="xs" variant="subtle" onClick={() => openFile(counterpart.healthFileId!)}>
                <Trans>Review linked file</Trans>
              </Button>
            )}
          </Group>
        </>
      ) : (
        <Note tone="neutral" mt>
          <Trans>
            The linked file has not been inventoried yet, so its pages cannot be shown. Run Scan files, then
            come back to compare them.
          </Trans>
        </Note>
      )}
    </Panel>
  )
}
