import { useId, useImperativeHandle, useState, type FormEvent, type Ref, type RefObject } from 'react'
import { Badge, Button, Collapse, NumberInput, Stack, Text, Textarea, UnstyledButton } from '@mantine/core'
import { useQueryClient } from '@tanstack/react-query'
import { Link } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { ApiError, archivedExistsSeriesId } from '../../api/client'
import { errorText } from '../../api/errorText'
import { useLibrarySettings, useRootFolders, useSources } from '../../api/hooks'
import {
  chapterRangeLabel,
  useApproveSeriesRequest,
  useEditSeriesRequest,
  useKeepSeriesRequest,
  useRejectSeriesRequest,
  type SeriesRequest,
} from '../../api/requests'
import { useRootFolderRoute, useRootFolderRules } from '../../api/rootFolderRules'
import { RestoreArchivedButton } from '../../components/discover/ArchivedRestore'
import { MONITOR_HELP, MONITOR_OPTIONS, MONITOR_SHORT } from '../../components/series/seriesActionLabels'
import { Callout } from '../../components/ui/Callout'
import { DrillPanes } from '../../components/ui/DrillPanes'
import { DrillBack, DrillChoices, DrillField, DrillRow, useDrillPages } from '../../components/ui/DrillPanel'
import { MetaList } from '../../components/ui/MetaList'
import { PendingLabel } from '../../components/ui/PendingLabel'
import { okButtonVars } from '../../components/ui/status'
import { formatNumber } from '../../format'
import { useLabel } from '../../i18n-context'
import { IconBell, IconCheck, IconChevronDown, IconFolder, IconListCheck, IconMessage2 } from '../../lib/icons'
import { useShownInline } from '../../lib/inlineErrors'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { needsFolder, yesKind, type Answer } from './decide'
import { storeRequest } from './cache'
import { SayNo } from './SayNo'

type Page = 'main' | 'folder' | 'range' | 'chapters' | 'note' | 'no'

const PARENTS: Record<Page, Page> = { main: 'main', folder: 'main', range: 'main', chapters: 'main', note: 'main', no: 'main' }

export interface DecidePanelHandle {
  openRange: () => void
}

/** Another admin was first, or the request is gone: nothing to answer any more. */
const isTaken = (error: unknown) =>
  error instanceof ApiError && (error.status === 404 || error.code === 'error.requests.alreadyResolved')

/** Lets a long path break after a folder instead of inside its name. */
const breakable = (path: string) => path.replace(/[\\/](?=.)/g, '$&\u200b')

/** The answers to a request, filled in from the settings and changed in place, and the yes and the no. */
export function DecidePanel({
  request: r,
  names,
  missing,
  card,
  onHold,
  onAnswer,
  ref,
}: {
  request: SeriesRequest
  names: string
  missing: number | undefined
  card: RefObject<HTMLElement | null>
  onHold: (id: number, held: boolean) => void
  onAnswer: (answer: Answer, focusWasHere: boolean) => void
  ref?: Ref<DecidePanelHandle>
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const queryClient = useQueryClient()
  const pages = useDrillPages<Page>('main', PARENTS)
  const approve = useApproveSeriesRequest()
  const reject = useRejectSeriesRequest()
  const keep = useKeepSeriesRequest()
  const edit = useEditSeriesRequest()

  const asksFolder = needsFolder(r)
  const foldersQuery = useRootFolders()
  const folders = foldersQuery.data
  const rulesQuery = useRootFolderRules(asksFolder)
  const { data: librarySettings } = useLibrarySettings()
  const { data: sources } = useSources(asksFolder)
  // With one folder there is nothing to choose, and without rules nothing to ask.
  const byRules = asksFolder && (folders?.length ?? 0) > 1 && (rulesQuery.data?.some((rule) => rule.enabled) ?? false)
  const route = useRootFolderRoute(byRules ? r.metadataProviderId : null, 'request', r.userId)
  // The folder row waits for a choice then, which is all there is to say about it.
  useShownInline(route.error)

  const [pickedFolder, setPickedFolder] = useState<number | null>(null)
  const [mode, setMode] = useState<string | null>(null)
  const [note, setNote] = useState('')
  const [start, setStart] = useState<number | ''>('')
  const [end, setEnd] = useState<number | ''>('')
  const [failure, setFailure] = useState<unknown>(null)
  const [busy, setBusy] = useState<Answer['kind'] | null>(null)
  const phone = usePhoneWidth()
  const [open, setOpen] = useState(false)
  const rowsId = useId()

  const folderOf = (id: number | null | undefined) => folders?.find((folder) => folder.id === id)
  const ruled = folderOf(route.data?.rootFolderId)
  const folder = folderOf(pickedFolder) ?? (folders?.length === 1 ? folders[0] : ruled)
  const looking = asksFolder && (foldersQuery.isLoading || rulesQuery.isLoading || route.isLoading)
  const noFolders = asksFolder && folders?.length === 0
  const path = folder && breakable(folder.path)
  const folderName = folder && (folder.path.split(/[\\/]/).filter(Boolean).at(-1) ?? folder.path)
  const folderValue = looking
    ? t`Looking up...`
    : !path
      ? t`Choose a folder`
      : folder === ruled && pickedFolder === null
        ? t`${path}, by your rule`
        : path
  const monitor = mode ?? librarySettings?.newSeriesMonitorMode ?? 'All'

  const hasSource = sources === undefined || sources.some((source) => source.enabled)
  const yes = yesKind(r, missing, hasSource)
  const count = yes.kind === 'download' && yes.count !== null ? formatNumber(yes.count) : null
  const yesLabel =
    yes.kind === 'add'
      ? t`Add`
      : yes.kind === 'addAndDownload'
        ? t`Add and download`
        : yes.kind === 'approve'
          ? t`Approve`
          : count
            ? t`Download ${count}`
            : t`Download`

  const whole = r.chapterStart === null && r.chapterEnd === null
  const total = r.chapterCount ? formatNumber(r.chapterCount) : null
  const chaptersValue =
    !asksFolder && missing !== undefined
      ? missing === 0
        ? t`All here`
        : t`The ${formatNumber(missing)} missing`
      : whole && total
        ? t`All ${total}`
        : chapterRangeLabel(r.chapterStart, r.chapterEnd)

  const monitorLabel = MONITOR_SHORT[monitor] ? renderLabel(MONITOR_SHORT[monitor]) : monitor
  // What waits for a choice is never behind the line.
  const foldable = phone && !(asksFolder && !looking && !folder && !noFolders)

  /** Opens the page of a row, which stays in view for the way back. */
  const openRow = (page: Page) => {
    setOpen(true)
    pages.open(page)
  }

  const openRange = () => {
    setStart(r.chapterStart ?? '')
    setEnd(r.chapterEnd ?? '')
    setFailure(null)
    openRow('range')
  }
  useImperativeHandle(ref, () => ({ openRange }))

  /** Sends one answer. The card stays until the server has said yes to it. */
  const send = async (kind: Answer['kind'], call: () => Promise<SeriesRequest>) => {
    if (busy) return
    const hadFocus = card.current?.contains(document.activeElement) ?? false
    const focusIsHere = () =>
      hadFocus && (document.activeElement === document.body || (card.current?.contains(document.activeElement) ?? true))
    setBusy(kind)
    setFailure(null)
    onHold(r.id, true)
    try {
      const result = await call()
      storeRequest(queryClient, result)
      const there = kind === 'yes' && asksFolder && !result.queuedCount && (result.resolutionNote ?? '') !== note.trim()
      onAnswer({ request: r, kind, result, there }, focusIsHere())
    } catch (error) {
      if (isTaken(error)) {
        onAnswer({ request: r, kind: 'taken', result: null }, focusIsHere())
        void queryClient.invalidateQueries({ queryKey: ['requests'] })
      } else {
        setFailure(error)
        setBusy(null)
        setOpen(true)
        if (error instanceof ApiError && error.code === 'error.requests.changedMeanwhile') {
          void queryClient.invalidateQueries({ queryKey: ['requests'] })
        }
      }
    } finally {
      onHold(r.id, false)
    }
  }

  const sayYes = () =>
    send('yes', () =>
      approve.mutateAsync({
        id: r.id,
        rootFolderId: asksFolder ? (folder?.id ?? null) : null,
        monitorNewItems: asksFolder ? monitor : undefined,
        note: note.trim() || null,
        seen: { chapterStart: r.chapterStart, chapterEnd: r.chapterEnd },
      }),
    )

  const saveRange = async (event: FormEvent) => {
    event.preventDefault()
    setFailure(null)
    try {
      const result = await edit.mutateAsync({
        id: r.id,
        chapterStart: start === '' ? null : start,
        chapterEnd: end === '' ? null : end,
      })
      storeRequest(queryClient, result)
      pages.back()
    } catch (error) {
      setFailure(error)
    }
  }

  if (r.status === 'Processing' && !busy) {
    return (
      <div className="requests-decide">
        <Badge size="sm" variant="light" color="var(--info)">
          <Trans>Approval in progress</Trans>
        </Badge>
      </div>
    )
  }

  const archivedSeriesId = archivedExistsSeriesId(failure)
  const problem = failure != null && (
    <Callout
      tone={archivedSeriesId === null ? 'danger' : 'warn'}
      role="alert"
      className="requests-problem"
      actions={
        archivedSeriesId !== null && (
          <RestoreArchivedButton seriesId={archivedSeriesId} size="xs" onRestored={() => setFailure(null)} />
        )
      }
    >
      {errorText(failure)}
    </Callout>
  )
  const { title } = r

  return (
    <div
      className="requests-decide"
      onKeyDown={(event) => {
        if (event.key !== 'Escape' || pages.page === 'main' || busy) return
        event.stopPropagation()
        pages.back()
      }}
    >
      <DrillPanes page={pages.page} depth={pages.depth} bleed={4}>
        {pages.page === 'main' && (
          <>
            {noFolders && (
              <Callout tone="warn" className="requests-problem">
                <Trans>
                  Add a root folder first, in <Link to="/settings?tab=library&s=root-folders">Settings under Library</Link>.
                </Trans>
              </Callout>
            )}
            {foldable && (
              <UnstyledButton
                className="drill-row requests-defaults"
                aria-expanded={open}
                aria-controls={rowsId}
                disabled={busy !== null}
                onClick={() => setOpen(!open)}
              >
                <IconListCheck size={16} className="drill-row-icon" aria-hidden />
                <span className="requests-defaults-text">
                  <MetaList
                    inline
                    items={[
                      whole && total && !(missing !== undefined && !asksFolder) ? t`All ${total} chapters` : chaptersValue,
                      asksFolder && (looking ? folderValue : folder && <bdi key="folder">{folderName}</bdi>),
                      mode !== null && monitorLabel,
                      note.trim(),
                    ]}
                  />
                </span>
                <IconChevronDown size={16} className="drill-row-chevron" aria-hidden />
              </UnstyledButton>
            )}
            <Collapse id={rowsId} expanded={!foldable || open}>
              {asksFolder && !noFolders && (
                <div data-waits={(!looking && !folder) || undefined} className="requests-folder">
                  <DrillRow
                    ref={pages.rowRef('folder')}
                    icon={IconFolder}
                    label={<Trans>Folder</Trans>}
                    value={folderValue}
                    disabled={busy !== null || !folders}
                    onClick={() => openRow('folder')}
                  />
                </div>
              )}
              <DrillRow
                ref={pages.rowRef('range')}
                icon={IconListCheck}
                label={<Trans>Chapters</Trans>}
                value={chaptersValue}
                disabled={busy !== null}
                onClick={openRange}
              />
              {asksFolder && (
                <DrillRow
                  ref={pages.rowRef('chapters')}
                  icon={IconBell}
                  label={<Trans>New chapters</Trans>}
                  value={monitorLabel}
                  disabled={busy !== null}
                  onClick={() => openRow('chapters')}
                />
              )}
              <DrillRow
                ref={pages.rowRef('note')}
                icon={IconMessage2}
                label={<Trans>Your note</Trans>}
                value={note.trim() || t`None`}
                disabled={busy !== null}
                onClick={() => openRow('note')}
              />
            </Collapse>
            {problem}
            <div className="requests-buttons">
              <Button
                color="var(--ok)"
                vars={okButtonVars}
                leftSection={<IconCheck size={16} />}
                data-reflow-focus
                className="requests-yes"
                disabled={asksFolder && !folder}
                loading={busy === 'yes'}
                aria-label={t`${yesLabel}: ${title}`}
                onClick={() => void sayYes()}
              >
                <PendingLabel pending={asksFolder ? <Trans>Adding</Trans> : <Trans>Queueing</Trans>}>{yesLabel}</PendingLabel>
              </Button>
              <Button
                variant="default"
                disabled={busy !== null}
                aria-label={t`Not this one: ${title}`}
                onClick={() => {
                  setFailure(null)
                  pages.open('no')
                }}
                ref={pages.rowRef('no')}
              >
                <Trans>Not this one</Trans>
              </Button>
            </div>
          </>
        )}

        {pages.page === 'folder' && (
          <>
            <DrillBack ref={pages.backRef} title={<Trans>Folder</Trans>} onBack={pages.back} />
            <div className="drill-scroll">
              <DrillChoices
                label={t`Folder`}
                value={folder ? String(folder.id) : ''}
                options={(folders ?? []).map((option) => ({
                  value: String(option.id),
                  label: breakable(option.path),
                  hint: option === ruled ? t`Your rule picks this one.` : undefined,
                }))}
                onPick={(value) => {
                  setPickedFolder(Number(value))
                  pages.back()
                }}
              />
            </div>
          </>
        )}

        {pages.page === 'range' && (
          <>
            <DrillBack ref={pages.backRef} title={<Trans>Chapters</Trans>} onBack={pages.back} />
            <Stack component="form" gap="xs" className="requests-page" onSubmit={(event: FormEvent) => void saveRange(event)}>
              <div className="drill-range">
                <NumberInput
                  label={t`From`}
                  placeholder={t`first`}
                  value={start}
                  onChange={(value) => setStart(typeof value === 'number' ? value : '')}
                  min={0}
                  decimalScale={3}
                />
                <NumberInput
                  label={t`To`}
                  placeholder={t`latest`}
                  value={end}
                  onChange={(value) => setEnd(typeof value === 'number' ? value : '')}
                  min={0}
                  decimalScale={3}
                />
              </div>
              <Text size="xs" c="var(--ink-3)">
                <Trans>Leave a field blank for no bound. Approving queues exactly this range.</Trans>
              </Text>
              {problem}
              <Button type="submit" size="sm" loading={edit.isPending}>
                <Trans>Save range</Trans>
              </Button>
            </Stack>
          </>
        )}

        {pages.page === 'chapters' && (
          <>
            <DrillBack ref={pages.backRef} title={<Trans>New chapters</Trans>} onBack={pages.back} />
            <DrillChoices
              label={t`New chapters`}
              value={monitor}
              options={MONITOR_OPTIONS.map((option) => ({
                value: option.value,
                label: renderLabel(option.label),
                hint: renderLabel(MONITOR_HELP[option.value]),
              }))}
              onPick={(value) => {
                setMode(value)
                pages.back()
              }}
            />
          </>
        )}

        {pages.page === 'note' && (
          <>
            <DrillBack ref={pages.backRef} title={<Trans>Your note</Trans>} onBack={pages.back} />
            <DrillField title={<Trans>Goes with your yes</Trans>}>
              <Textarea
                aria-label={t`Your note`}
                placeholder={t`Shown to whoever asked`}
                value={note}
                onChange={(event) => setNote(event.currentTarget.value)}
                autosize
                minRows={2}
                maxRows={8}
              />
            </DrillField>
          </>
        )}

        {pages.page === 'no' && (
          <SayNo
            request={r}
            names={names}
            backRef={pages.backRef}
            problem={problem}
            busy={busy === 'no' ? 'no' : busy === 'later' ? 'later' : null}
            onBack={pages.back}
            onNo={(reason) => void send('no', () => reject.mutateAsync({ id: r.id, note: reason }))}
            onLater={() => void send('later', () => keep.mutateAsync({ id: r.id, keep: true }))}
          />
        )}
      </DrillPanes>
    </div>
  )
}
