import { memo, startTransition, Suspense, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { ReactNode } from 'react'
import { plural, t as staticT } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import type { MessageDescriptor } from '@lingui/core'
import { Box, Button, Group, Loader, Popover, Skeleton, Table, Text, VisuallyHidden } from '@mantine/core'
import {
  IconBook,
  IconChevronDown,
  IconChevronRight,
  IconCircleCheck,
  IconClock,
  IconDeviceMobileCheck,
  IconDeviceMobileDown,
  IconDeviceMobileOff,
  IconDeviceMobileX,
  IconDeviceTv,
  IconDotsVertical,
  IconDownload,
  IconEye,
  IconEyeCheck,
  IconEyeOff,
  IconFileUnknown,
  IconLink,
  IconLinkOff,
  IconListCheck,
  IconLock,
  IconLockOpen,
  IconMinus,
  IconNote,
  IconPhotoSearch,
  IconCircleArrowUp,
  IconTrash,
  IconTrashX,
  IconUsers,
} from '../../lib/icons'
import { OverflowButton } from '../ui/OverflowButton'
import type { NoteCountDto } from '../../api/notes'
import { retryableLazy } from '../../lib/retryableLazy'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { NoteDialogLayerContext } from '../notes/noteDialogLayer'
import { queueErrorMessage, queueProgressText } from '../../api/queue'
import type { ChapterProgressDto, ChapterReadState } from '../../api/reader'
import type { ChapterDto, QueueItemDto } from '../../api/types'
import { chapterLabel as houseChapterLabel, chapterRangeLabel, formatCalendarDate, formatDate } from '../../format'
import type { OfflineChapter } from '../../pwa/contract'
import type { SaveProgress } from '../../pwa/offlineChapters'
import type { AnimeMarker, AnimeRange, AnimeSpan } from '../../lib/animeCoverage'
import { DUR, pacedMs } from '../../lib/motion'
import { onPressKey, pressable } from '../../lib/pressable'
import { useLinger } from '../../pages/reader/useLinger'
import type { PickChapter } from '../SourceCompareModal'
import { MetaList } from '../ui/MetaList'
import { Menu } from '../ui/Menu'
import { queueStatusVisual } from '../ui/status'
import { FileQualityBadge } from './FileQualityBadge'
import { HoverTooltip } from './HoverTooltip'
import { LightActionIcon, LightBadge, LightCheckbox, LightGroup, LightSwitch, LightTd, LightText, LightTr } from './lightMantine'
import { pressEye, rowMarked } from './markMovement'
import { chapterLabel, finishedChapterCount, readStateOf, type FileOrigin, type VolumeGroup, type VolumeQueueState } from './chapterTable'
import { displayChapterTitle } from '../../lib/chapterTitle'
import { Tooltip } from '../ui/Tooltip'
import { ProgressBar } from '../ui/ProgressBar'

const LazyChapterNotesDropdown = retryableLazy(() =>
  import('../notes/NotesDropdown').then((m) => ({ default: m.ChapterNotesDropdown })),
)

/**
 * Defers mounting Mantine Menu (Floating UI + Popover + Portal + items) until the overflow button
 * is first clicked. A 600-chapter table otherwise mounts 500+ hidden Menus and OverflowButtons at rest.
 */
export function LazyRowMenu({
  ariaLabel,
  sheetTitle,
  renderDropdown,
}: {
  ariaLabel: string
  /** The row itself, for the title of the sheet on a phone. */
  sheetTitle?: string
  renderDropdown: () => ReactNode
}) {
  const [mounted, setMounted] = useState(false)
  const [opened, setOpened] = useState(false)

  if (!mounted) {
    return (
      <LightActionIcon
        variant="subtle"
        color="var(--neutral)"
        data-row-action=""
        aria-label={ariaLabel}
        aria-haspopup="menu"
        aria-expanded={false}
        onClick={() => {
          setMounted(true)
          setOpened(true)
        }}
      >
        <IconDotsVertical size={19} />
      </LightActionIcon>
    )
  }

  return (
    <Menu shadow="md" position="bottom-end" withinPortal sheetTitle={sheetTitle} opened={opened} onChange={setOpened}>
      <Menu.Target>
        <OverflowButton data-row-action="" aria-label={ariaLabel} />
      </Menu.Target>
      <Menu.Dropdown>{renderDropdown()}</Menu.Dropdown>
    </Menu>
  )
}

/** Stable for the page's lifetime (see `useStableActions`), so rows never re-render over a handler. */
export type ChapterRowActions = {
  clickRow: (id: number, shiftKey: boolean) => void
  toggleWanted: (id: number, wanted: boolean) => void
  setRead: (id: number, read: boolean) => void
  link: (id: number) => void
  download: (id: number, label: string) => void
  pickChapter: (pick: PickChapter) => void
  upgradeNow: (id: number) => void
  setTrusted: (fileId: number, trusted: boolean) => void
  deleteFile: (id: number) => void
  saveOffline: (id: number) => void
  removeOffline: (id: number) => void
  openNotes: (id: number) => void
  /** The chapters "Mark read up to here" would change: up to this one, with a file, not read. */
  unreadUpTo: (id: number) => number[]
  markRead: (ids: number[]) => void
  toggleSpanFold: (key: string) => void
  setMarkerRef: (key: string, el: HTMLElement | null) => void
}

export type ChapterSpanRowActions = {
  applyWanted: (chapterIds: number[], wanted: boolean) => void
  applyReadState: (chapterIds: number[], state: ChapterReadState) => void
  selectChapters: (chapterIds: number[]) => void
  /** Picks all of them, or takes all of them away when they are all picked. */
  togglePicks: (chapterIds: number[]) => void
  toggleSpanFold: (key: string) => void
}

export type ChapterVolumeRowActions = {
  applyWanted: (chapterIds: number[], wanted: boolean) => void
  applyReadState: (chapterIds: number[], state: ChapterReadState) => void
  download: (chapterIds: number[]) => void
  selectChapters: (chapterIds: number[]) => void
  /** Picks all of them, or takes all of them away when they are all picked. */
  togglePicks: (chapterIds: number[]) => void
  toggleVolume: (key: string) => void
}

/** How many of the chapters a folded season or a volume heading stands for are picked. */
export type PickedState = 'none' | 'some' | 'all'

const noChange = () => {}

/** Reads the chapters as the menu opens, and marks exactly the ones it counted. */
function ReadUpToHereItem({ chapterId, actions }: { chapterId: number; actions: ChapterRowActions }) {
  const [ids] = useState(() => actions.unreadUpTo(chapterId))
  if (ids.length === 0) return null
  return (
      <Menu.Item
          leftSection={<IconEyeCheck size={16} />}
          rightSection={
            <Text size="xs" c="var(--ink-3)" className="tnum">
              {plural(ids.length, { one: '# chapter', other: '# chapters' })}
            </Text>
          }
          onClick={() => actions.markRead(ids)}
      >
        <Trans>Mark read up to here</Trans>
      </Menu.Item>
  )
}

/** Stays for its fade when the next chapter is another one. */
function NextTag({ next }: { next: boolean }) {
  const drawn = useLinger(next, pacedMs(DUR.fast))
  if (!drawn) return null
  return (
      <LightBadge
          color="var(--brand)"
          className={next ? 'chapter-label chapter-next-tag' : 'chapter-label chapter-next-tag mv-fade-out'}
          data-gone={next ? undefined : ''}
          aria-hidden={!next || undefined}
      >
        <Trans context="chapter">Next</Trans>
      </LightBadge>
  )
}

/** What the Chapter column says before its anime pills. */
export function ChapterName({ chapter: c, next }: { chapter: ChapterDto; next: boolean }) {
  const { t } = useLingui()
  const { fileVolume } = c
  return (
      <LightGroup gap={6} wrap="nowrap">
        {c.fileVolume !== null && !c.isOneShot && c.number !== null && (
            <span className="chapter-lead-slot">
              <LightBadge color="var(--volume)" className="chapter-label" data-tip={t`Contained in a volume/compilation file`}>
                <Trans>Vol. {fileVolume}</Trans>
              </LightBadge>
            </span>
        )}
        <LightText fw={600} className="chapter-label chapter-number">
          {c.isOneShot || c.number === null
              ? chapterLabel(c)
              : c.fileVolume !== null
                  ? houseChapterLabel(c.number)
                  : chapterLabel(c)}
        </LightText>
        <NextTag next={next} />
      </LightGroup>
  )
}

type ChapterRowProps = {
  chapter: ChapterDto
  /** The chapter Read opens. */
  next?: boolean
  progress: ChapterProgressDto | undefined
  /** Notes on this chapter; absent when it has none or the counts are unavailable. */
  noteCounts?: NoteCountDto
  queueItem: QueueItemDto | undefined
  selectMode: boolean
  selected: boolean
  hasAnimeMarkers: boolean
  /** The anime markers at this chapter number, the same array instance across renders. */
  markers: AnimeMarker[] | undefined
  /** Only passed to rows that carry markers, so folding a season doesn't re-render the rest. */
  foldedSpans: ReadonlySet<string> | undefined
  spanForMarker: (num: number, kind: 'start' | 'end', label: string) => AnimeSpan | undefined
  /** Off while grouped by volume: the badges still mark a season's ends, but volumes are what fold. */
  spanFoldable?: boolean
  canEditMetadata: boolean
  canDownload: boolean
  canDelete: boolean
  canFindBetterCopy: boolean
  /** Why the actions that talk to a source are switched off (an archived series), or null while they work. */
  sourceToolsDisabledReason?: string | null
  /** This browser can keep chapters for offline reading (a secure context with a service worker). */
  canSaveOffline: boolean
  /** This device's copy of the chapter, if it keeps one. */
  offline: OfflineChapter | undefined
  /** Pages stored so far while the copy is being made. */
  offlineSaving: SaveProgress | undefined
  wantedPending: boolean
  readPending: boolean
  downloadPending?: boolean
  upgradePending: boolean
  upgradingThis: boolean
  fileOrigin: (name: string, releaseName: string | null) => FileOrigin
  renderLabel: (label: string | MessageDescriptor) => string
  actions: ChapterRowActions
  rowIndex?: number
}

export const ChapterRow = memo(function ChapterRow({
  chapter: c,
  next = false,
  progress: rowProgress,
  noteCounts,
  queueItem,
  selectMode,
  selected: isSelected,
  hasAnimeMarkers,
  markers,
  foldedSpans,
  spanForMarker,
  spanFoldable = true,
  canEditMetadata,
  canDownload,
  canDelete,
  canFindBetterCopy,
  sourceToolsDisabledReason = null,
  canSaveOffline,
  offline,
  offlineSaving,
  wantedPending,
  readPending,
  downloadPending = false,
  upgradePending,
  upgradingThis,
  fileOrigin,
  renderLabel,
  actions,
  rowIndex,
}: ChapterRowProps) {
  const { t } = useLingui()
  const chapterLbl = chapterLabel(c)
  const { read, inProgress, external, watched } = readStateOf(rowProgress)
  const pageIndex = rowProgress ? rowProgress.pageIndex + 1 : null
  const pageCount = rowProgress ? rowProgress.pageCount : null
  const removing = c.hasFile && c.fileDeleteDueAt !== null
  const row = useRef<HTMLTableRowElement>(null)
  const wasRead = useRef(read)
  useLayoutEffect(() => {
    if (read && !wasRead.current && row.current) rowMarked(row.current)
    wasRead.current = read
  }, [read])
  return (
      <LightTr
          ref={row}
          data-row-idx={rowIndex}
          data-muted={c.wanted || c.hasFile || c.fileAutoRemoved ? undefined : ''}
          className={[
            watched
                ? 'chapter-row-watched'
                : read
                    ? 'chapter-row-read'
                    : inProgress
                        ? 'chapter-row-reading'
                        : '',
            removing ? 'chapter-row-removing' : '',
            selectMode ? 'chapter-row-selectable' : '',
            isSelected ? 'chapter-row-selected' : '',
          ]
              .filter(Boolean)
              .join(' ') || undefined}
          onClick={selectMode ? (e) => actions.clickRow(c.id, e.shiftKey) : undefined}
          tabIndex={selectMode ? 0 : undefined}
          onKeyDown={
            selectMode ? onPressKey((e) => actions.clickRow(c.id, e.shiftKey)) : undefined
          }
          aria-selected={selectMode ? isSelected : undefined}
      >
        {/* While selecting, a tick box stands in the switch's place and leaves its click to the row, which
            knows about Shift. The actions cell stays live, so its clicks mustn't reach the row. */}
        <LightTd onClick={selectMode ? undefined : (e) => e.stopPropagation()}>
          {selectMode ? (
              <LightCheckbox checked={isSelected} tabIndex={-1} aria-label={t`Select ${chapterLbl}`} onChange={noChange} />
          ) : (
              <LightSwitch
                  checked={c.wanted}
                  disabled={!canEditMetadata || wantedPending}
                  aria-label={t`Want ${chapterLbl}`}
                  onChange={(e) => actions.toggleWanted(c.id, e.currentTarget.checked)}
              />
          )}
        </LightTd>
        {/* The marker slot is reserved on every row, not just the ones carrying a badge:
            the season lines run down that slot, and a label free to grow into it on the
            other 200 rows would have the line drawn straight through it. */}
        <LightTd className={hasAnimeMarkers ? 'chapter-cell' : undefined} data-chapter-number={c.number ?? undefined}>
          <ChapterName chapter={c} next={next} />
          {hasAnimeMarkers && c.number !== null && markers && markers.length > 0 && (
              <div className="chapter-span-markers">
                {markers.map((marker, i) => {
                  // A marker that starts or ends an included span doubles as its fold
                  // control and as the anchor the overlay measures its line from;
                  // everything else (an unpaired end, or one bumped by the 3-lane cap) is
                  // a plain informational badge, same as always.
                  const span = spanForMarker(c.number!, marker.kind, marker.label)
                  const foldable = span !== undefined && spanFoldable
                  const folded = foldable && (foldedSpans?.has(span.key) ?? false)
                  const { label: markerLabel } = marker
                  return (
                      <HoverTooltip
                          key={i}
                          label={
                            foldable
                                ? marker.kind === 'start'
                                    ? folded
                                        ? t`${markerLabel} Anime adaptation starts here. Click to expand.`
                                        : t`${markerLabel} Anime adaptation starts here. Click to collapse.`
                                    : folded
                                        ? t`${markerLabel} Anime adaptation ends here. Click to expand.`
                                        : t`${markerLabel} Anime adaptation ends here. Click to collapse.`
                                : marker.kind === 'start'
                                    ? t`${markerLabel} Anime adaptation starts here`
                                    : t`${markerLabel} Anime adaptation ends here`
                          }
                      >
                        <LightBadge
                            color="var(--anime)"
                            className={`chapter-span-marker${foldable ? ' chapter-span-badge' : ''}`}
                            data-span-fold={foldable && marker.kind === 'start' ? span.key : undefined}
                            ref={
                              span
                                  ? (el: HTMLDivElement | null) =>
                                      actions.setMarkerRef(`${span.key}:${marker.kind}`, el)
                                  : undefined
                            }
                            // Only a fold control keeps the click; a plain badge lets it reach the row,
                            // so select mode still picks the chapter.
                            {...(foldable
                                ? pressable((e) => {
                                  e.stopPropagation()
                                  actions.toggleSpanFold(span.key)
                                })
                                : {})}
                        >
                          <span aria-hidden>{marker.label}</span>
                          {/* The tooltip is pointer-only, and list rows hide the line, so the badge
                              says which end it marks to a screen reader too. */}
                          <VisuallyHidden>
                            {marker.kind === 'start'
                                ? t`${markerLabel} Anime adaptation starts here`
                                : t`${markerLabel} Anime adaptation ends here`}
                          </VisuallyHidden>
                        </LightBadge>
                      </HoverTooltip>
                  )
                })}
              </div>
          )}
        </LightTd>
        <LightTd className="chapter-released">
          <LightText c="var(--ink-3)" className="chapter-label">
            {c.releaseDate ? formatCalendarDate(c.releaseDate) : '-'}
          </LightText>
        </LightTd>
        <LightTd>
          <LightText c="var(--ink-3)" lineClamp={1}>
            {displayChapterTitle(c)}
          </LightText>
        </LightTd>
        <LightTd>
          {/* Where the file on disk actually came from, which is what makes a source
              comparison actionable: the winner is often not what you already have. */}
          {c.hasFile && c.fileSourceName && (
              (() => {
                const origin = fileOrigin(c.fileSourceName, c.fileReleaseName)
                // Side by side, wrapping only when the column is too narrow: stacked, the two
                // pills made every row about 61px tall for one line of data.
                return (
                    <LightGroup gap={4} wrap="wrap">
                      <HoverTooltip label={origin.hint} disabled={!origin.hint}>
                        <LightBadge color="var(--neutral)">
                          {origin.label}
                        </LightBadge>
                      </HoverTooltip>
                      <FileQualityBadge quality={c.fileQuality} />
                    </LightGroup>
                )
              })()
          )}
        </LightTd>
        <LightTd>
          {/* Wraps rather than clipping: a re-read chapter carries three badges. */}
          <LightGroup gap={6} wrap="wrap">
            {queueItem ? (
                (() => {
                  const visual = queueStatusVisual(queueItem.status)
                  const failure = queueErrorMessage(queueItem, renderLabel)
                  const queueTone = visual.color
                  const progress = queueProgressText(queueItem)
                  const release = queueItem.releaseTitle
                  const volumeTip = release === null ? null : t`Comes with ${release}`
                  return (
                      <Tooltip
                        label={failure ?? volumeTip}
                        disabled={failure === null && volumeTip === null}
                        maw={320}
                      >
                        <Group gap={6} wrap="nowrap">
                          {/* A volume's bar is in the banner above, not once per chapter. */}
                          {release === null && queueItem.pagesTotal > 0 && (
                              <ProgressBar
                                  kind="working"
                                  value={queueItem.pagesDone}
                                  max={queueItem.pagesTotal}
                                  moving={queueItem.status === 'Downloading'}
                                  tone={queueItem.status === 'Failed' ? 'danger' : queueItem.status === 'RateLimited' ? 'warn' : undefined}
                                  style={{ width: 72 }}
                              />
                          )}
                          <LightBadge
                              color={queueTone}
                              leftSection={<visual.Icon size={12} />}
                              className="tnum"
                          >
                            {progress === null ? renderLabel(visual.label) : `${renderLabel(visual.label)} ${progress}`}
                          </LightBadge>
                        </Group>
                      </Tooltip>
                  )
                })()
            ) : c.hasFile && c.fileMissing ? (
                <HoverTooltip
                    label={t`The last health scan couldn't find this file on disk. Relink files finds it if it was moved or renamed.`}
                    maw={280}
                >
                  <LightBadge color="var(--warn)" leftSection={<IconFileUnknown size={12} />}>
                    <Trans>File missing</Trans>
                  </LightBadge>
                </HoverTooltip>
            ) : c.hasFile ? (
                <>
                  <LightBadge color="var(--ok)" leftSection={<IconCircleCheck size={12} />}>
                    <Trans>Downloaded</Trans>
                  </LightBadge>
                  {c.fileDeleteDueAt && (() => {
                    const daysLeft = Math.max(
                        0,
                        Math.ceil((Date.parse(c.fileDeleteDueAt) - Date.now()) / 86_400_000),
                    )
                    const dueOn = formatDate(c.fileDeleteDueAt)
                    return (
                        <HoverTooltip
                            label={t`Everyone has read this chapter, so read file cleanup deletes the file around ${dueOn}. It gets no upgrades until then.`}
                            maw={280}
                        >
                          <LightBadge color="var(--warn)" leftSection={<IconClock size={12} />}>
                            {daysLeft === 0
                                ? t`Removal pending`
                                : plural(daysLeft, {
                                  one: 'Removed in # day',
                                  other: 'Removed in # days',
                                })}
                          </LightBadge>
                        </HoverTooltip>
                    )
                  })()}
                </>
            ) : c.fileRemovedAt && c.fileAutoRemoved ? (
                (() => {
                  const removedOn = formatDate(c.fileRemovedAt)
                  return (
                      <HoverTooltip
                          label={t`Read file cleanup deleted the file on ${removedOn} after everyone read it. Turn Wanted back on to download it again.`}
                          maw={280}
                      >
                        <LightBadge color="var(--neutral)" leftSection={<IconTrashX size={12} />}>
                          <Trans>Auto-removed</Trans>
                        </LightBadge>
                      </HoverTooltip>
                  )
                })()
            ) : c.fileRemovedAt ? (
                <HoverTooltip label={t`The file was deleted on purpose. Maki won't download it again unless you ask.`}>
                  <LightBadge color="var(--neutral)" leftSection={<IconTrash size={12} />}>
                    <Trans>File removed</Trans>
                  </LightBadge>
                </HoverTooltip>
            ) : (
                <LightBadge color="var(--neutral)">
                  <Trans>Not downloaded</Trans>
                </LightBadge>
            )}
            {c.delistedAt && (() => {
              const delistedOn = formatDate(c.delistedAt)
              return (
                  <HoverTooltip
                      label={t`No source has listed this chapter since ${delistedOn}. A source may have filed it here by mistake, so check the file. Sources also drop chapters after a licence takedown, and then the file is fine.`}
                      maw={280}
                  >
                    <LightBadge
                        color={c.hasFile ? 'var(--warn)' : 'var(--neutral)'}
                        leftSection={<IconLinkOff size={12} />}
                    >
                      <Trans>Delisted</Trans>
                    </LightBadge>
                  </HoverTooltip>
              )
            })()}
            {offline && <OfflineBadge record={offline} saving={offlineSaving} />}
            {read && (
                <HoverTooltip
                    label={
                      watched
                          ? t`Marked watched, not read. Doesn't count toward reading stats`
                          : external
                              ? t`Read outside Maki`
                              : t`Read in Maki`
                    }
                >
                  <LightBadge
                      className="chapter-read-tag"
                      color={watched ? 'var(--anime)' : 'var(--brand)'}
                      leftSection={
                        watched ? <IconDeviceTv size={12} /> : <IconEyeCheck size={12} />
                      }
                  >
                    {watched ? <Trans>Watched</Trans> : <Trans>Read</Trans>}
                  </LightBadge>
                </HoverTooltip>
            )}
            {/* Shown alongside Read when a finished chapter is being re-read. */}
            {inProgress && (
                <LightBadge color="var(--brand)">
                  {/* pageCount is 0 on rows imported from Kavita: the reader fills it
                      in on first open, so show a plain label until then. */}
                  {rowProgress && rowProgress.pageCount > 0 ? (
                      <Trans>Page {pageIndex}/{pageCount}</Trans>
                  ) : (
                      <Trans>Reading</Trans>
                  )}
                </LightBadge>
            )}
          </LightGroup>
        </LightTd>
        <LightTd onClick={(e) => e.stopPropagation()}>
          <LightGroup gap={2} wrap="nowrap" justify="flex-end">
            {noteCounts && (noteCounts.mine > 0 || noteCounts.shared > 0) && (
                <ChapterNotesCount
                    chapter={c}
                    counts={noteCounts}
                    name={chapterLbl}
                    spoilerGuard={!(read || watched)}
                    onOpenSheet={actions.openNotes}
                />
            )}
            {/* Marking read needs the file for its page count, so without one the button only clears progress. */}
            {c.hasFile ? (
                <LightActionIcon
                    variant={read ? 'light' : 'subtle'}
                    color={read ? 'var(--brand)' : 'var(--neutral)'}
                    data-row-action={read ? undefined : ''}
                    data-tip={read ? t`Mark unread` : t`Mark read`}
                    loading={readPending}
                    onClickCapture={(e) => pressEye(e.currentTarget)}
                    onClick={() => actions.setRead(c.id, !read)}
                    aria-label={t`Toggle read state of ${chapterLbl}`}
                >
                  {!read ? <IconEye size={19} /> : <IconEyeOff size={19} />}
                </LightActionIcon>
            ) : (read || inProgress) && (
                <LightActionIcon
                    variant="light"
                    color="var(--brand)"
                    data-tip={read ? t`Mark unread` : t`Clear reading progress`}
                    loading={readPending}
                    onClick={() => actions.setRead(c.id, false)}
                    aria-label={read ? t`Mark ${chapterLbl} unread` : t`Clear reading progress of ${chapterLbl}`}
                >
                  <IconEyeOff size={19} />
                </LightActionIcon>
            )}
            {c.hasFile && (
                <LightActionIcon
                    to={`/read/${c.id}`}
                    variant="subtle"
                    color="brand"
                    data-tip={t({ message: 'Read', context: 'open to read' })}
                    aria-label={t`Read ${chapterLbl}`}
                >
                  <IconBook size={19} />
                </LightActionIcon>
            )}
            {!c.hasFile && canEditMetadata && (
                <LightActionIcon
                    variant="subtle"
                    color="var(--neutral)"
                    data-row-action=""
                    data-tip={t`Link to a file already on disk`}
                    onClick={() => actions.link(c.id)}
                    aria-label={t`Link ${chapterLbl} to a file`}
                >
                  <IconLink size={19} />
                </LightActionIcon>
            )}
            {!c.hasFile && canDownload && (
                <LightActionIcon
                    variant="subtle"
                    color="brand"
                    data-tip={sourceToolsDisabledReason ?? t`Download this chapter`}
                    loading={downloadPending}
                    data-disabled={sourceToolsDisabledReason !== null || undefined}
                    aria-disabled={sourceToolsDisabledReason !== null || undefined}
                    onClick={() => {
                      if (!downloadPending && sourceToolsDisabledReason === null) actions.download(c.id, chapterLbl)
                    }}
                    aria-label={t`Download ${chapterLbl}`}
                >
                  <IconDownload size={19} />
                </LightActionIcon>
            )}
            {c.hasFile && (
                <LazyRowMenu
                    ariaLabel={t`More actions for ${chapterLbl}`}
                    sheetTitle={chapterLbl}
                    renderDropdown={() => (
                        <>
                          {c.number !== null && <ReadUpToHereItem chapterId={c.id} actions={actions} />}
                          <Menu.Item
                              leftSection={read ? <IconEyeOff size={16} /> : <IconEyeCheck size={16} />}
                              onClick={() => actions.setRead(c.id, !read)}
                          >
                            {read ? <Trans>Mark unread</Trans> : <Trans>Mark read</Trans>}
                          </Menu.Item>
                          {(canDownload || canDelete || canSaveOffline) && <Menu.Divider />}
                          {canSaveOffline && (!offline || offline.state === 'error') && (
                              <Menu.Item
                                  leftSection={<IconDeviceMobileDown size={16} />}
                                  onClick={() => actions.saveOffline(c.id)}
                              >
                                <Trans>Save for offline</Trans>
                              </Menu.Item>
                          )}
                          {canSaveOffline && offline && (
                              <Menu.Item
                                  leftSection={<IconDeviceMobileOff size={16} />}
                                  onClick={() => actions.removeOffline(c.id)}
                              >
                                <Trans>Remove from this device</Trans>
                              </Menu.Item>
                          )}
                          {canSaveOffline && (canDownload || canDelete) && <Menu.Divider />}
                          {canDownload && c.number !== null && canFindBetterCopy && !removing && (
                              <Tooltip label={sourceToolsDisabledReason} position="left" disabled={sourceToolsDisabledReason === null} events={{ hover: true, focus: true, touch: true }}>
                              <Menu.Item
                                  leftSection={<IconPhotoSearch size={16} />}
                                  data-disabled={sourceToolsDisabledReason !== null || undefined}
                                  aria-disabled={sourceToolsDisabledReason !== null || undefined}
                                  closeMenuOnClick={sourceToolsDisabledReason === null}
                                  onClick={() => {
                                    if (sourceToolsDisabledReason !== null) return
                                    actions.pickChapter({
                                      id: c.id,
                                      number: c.number!,
                                      label: chapterLbl,
                                      currentSourceName: c.fileSourceName,
                                    })
                                  }}
                              >
                                <Trans>Find better copy</Trans>
                              </Menu.Item>
                              </Tooltip>
                          )}
                          {canDownload && !removing && (
                          <Tooltip label={sourceToolsDisabledReason} position="left" disabled={sourceToolsDisabledReason === null} events={{ hover: true, focus: true, touch: true }}>
                          <Menu.Item
                              leftSection={upgradingThis ? <Loader size={16} /> : <IconCircleArrowUp size={16} />}
                              disabled={upgradePending}
                              data-disabled={sourceToolsDisabledReason !== null || undefined}
                              aria-disabled={sourceToolsDisabledReason !== null || undefined}
                              closeMenuOnClick={sourceToolsDisabledReason === null}
                              onClick={() => {
                                if (sourceToolsDisabledReason === null) actions.upgradeNow(c.id)
                              }}
                          >
                            <Trans>Upgrade now</Trans>
                          </Menu.Item>
                          </Tooltip>
                          )}
                          {canDownload && c.fileQuality && (
                              <Menu.Item
                                  leftSection={
                                    c.fileQuality.trusted
                                        ? <IconLockOpen size={16} />
                                        : <IconLock size={16} />
                                  }
                                  onClick={() => actions.setTrusted(c.fileQuality!.fileId, !c.fileQuality!.trusted)}
                              >
                                {c.fileQuality.trusted
                                    ? <Trans>Allow upgrades</Trans>
                                    : <Trans>Protect from upgrades</Trans>}
                              </Menu.Item>
                          )}
                          {canDelete && (
                              <>
                                {canDownload && <Menu.Divider />}
                                <Menu.Item
                                    color="var(--danger)"
                                    leftSection={<IconTrash size={16} />}
                                    onClick={() => actions.deleteFile(c.id)}
                                >
                                  <Trans>Delete file</Trans>
                                </Menu.Item>
                              </>
                          )}
                        </>
                    )}
                />
            )}
          </LightGroup>
        </LightTd>
      </LightTr>
  )
})

/** This device's copy of a chapter: being saved, saved, or failed. */
function OfflineBadge({ record, saving }: { record: OfflineChapter; saving: SaveProgress | undefined }) {
  const { t } = useLingui()
  if (record.state === 'error') {
    return (
        <LightBadge color="var(--danger)" leftSection={<IconDeviceMobileX size={12} />} data-tip={t`Saving for offline failed. Try again from the chapter's menu.`}>
          <Trans>Not saved</Trans>
        </LightBadge>
    )
  }
  if (record.state === 'saving' || record.state === 'stale') {
    const done = saving?.done ?? 0
    const total = saving?.total ?? 0
    return (
        <LightBadge color="var(--info)" className="tnum" leftSection={<IconDeviceMobileDown size={12} />} data-tip={t`Saving on this device for offline reading`}>
          {total > 0 ? <Trans>Saving {done}/{total}</Trans> : <Trans>Saving</Trans>}
        </LightBadge>
    )
  }
  return (
      <LightBadge color="var(--ok)" leftSection={<IconDeviceMobileCheck size={12} />} data-tip={t`Saved on this device for offline reading`}>
        <Trans>On this device</Trans>
      </LightBadge>
  )
}

/** "Ch. 1–270", or "Ch. 315+" for a season with no end marker yet. */
const spanRangeLabel = (span: AnimeSpan) => {
  const { from, to, openEnded } = span
  return openEnded ? staticT`Ch. ${from}+` : chapterRangeLabel(from, to)
}

type ChapterSpanRowProps = {
  span: AnimeSpan
  rows: ChapterDto[]
  readProgress: ReadonlyMap<number, ChapterProgressDto>
  hasAnimeMarkers: boolean
  readTracking: boolean
  canEditMetadata: boolean
  wantedPending: boolean
  /** Set in select mode: the heading's switch becomes a tick box for all of its chapters. */
  picked?: PickedState
  actions: ChapterSpanRowActions
  rowIndex?: number
}

/** The single row a folded span collapses to: the range, what's in it, and what to do with it. */
export const ChapterSpanRow = memo(function ChapterSpanRow({
  span,
  rows,
  readProgress,
  hasAnimeMarkers,
  readTracking,
  canEditMetadata,
  wantedPending,
  picked,
  actions,
  rowIndex,
}: ChapterSpanRowProps) {
  const { t } = useLingui()
  const { label: spanLabel } = span
  const total = rows.length
  const downloaded = rows.filter((c) => c.hasFile)
  const downloadedCount = downloaded.filter((c) => !c.fileMissing).length
  const states = downloaded.map((c) => readStateOf(readProgress.get(c.id)))
  const watchedCount = states.filter((st) => st.watched).length
  const readCount = states.filter((st) => st.read && !st.watched).length
  const done = watchedCount + readCount
  const ids = rows.map((c) => c.id)

  // A folded span stands in for every chapter under it, so its switch has to speak for all of
  // them. When they disagree there is no honest on/off to show: the track gets a half-filled
  // look and the thumb a dash, and clicking resolves the whole range to wanted (the same way a
  // tri-state checkbox settles), which is why `checked` is "all of them" and not "any of them".
  const wantedCount = rows.filter((c) => c.wanted).length
  const allWanted = wantedCount === rows.length
  const mixed = wantedCount > 0 && !allWanted

  return (
      <LightTr data-row-idx={rowIndex} className="chapter-span-row">
        <LightTd onClick={(e) => e.stopPropagation()}>
          {picked ? (
              <LightCheckbox
                  checked={picked === 'all'}
                  indeterminate={picked === 'some'}
                  aria-label={t`Select ${spanLabel}`}
                  onChange={() => actions.togglePicks(ids)}
              />
          ) : (
              <HoverTooltip
                  label={
                    mixed
                        ? plural(total, {
                            one: `${wantedCount} of # chapter wanted. Click to want all.`,
                            other: `${wantedCount} of # chapters wanted. Click to want all.`,
                          })
                        : allWanted
                            ? plural(total, { one: 'All # chapter wanted', other: 'All # chapters wanted' })
                            : plural(total, { one: 'None of the # chapter wanted', other: 'None of the # chapters wanted' })
                  }
              >
                <LightSwitch
                    checked={allWanted}
                    trackClassName={mixed ? 'chapter-span-wanted-mixed' : undefined}
                    thumbIcon={mixed ? <IconMinus size={10} /> : undefined}
                    aria-label={plural(total, {
                      one: `Wanted for ${spanLabel}: ${wantedCount} of # chapter`,
                      other: `Wanted for ${spanLabel}: ${wantedCount} of # chapters`,
                    })}
                    disabled={!canEditMetadata || wantedPending}
                    onChange={(e) => actions.applyWanted(ids, e.currentTarget.checked)}
                />
              </HoverTooltip>
          )}
        </LightTd>
        <LightTd className={hasAnimeMarkers ? 'chapter-cell' : undefined}>
          <LightGroup gap={6} wrap="nowrap">
            <span className="chapter-lead-slot">
              <LightBadge
                  color="var(--anime)"
                  leftSection={<IconDeviceTv size={12} />}
                  className="chapter-span-badge"
                  data-span-fold={span.key}
                  {...pressable(() => actions.toggleSpanFold(span.key))}
              >
                {span.label}
              </LightBadge>
            </span>
            <LightText fw={600} className="chapter-label chapter-number">
              {spanRangeLabel(span)}
            </LightText>
          </LightGroup>
        </LightTd>
        <LightTd />
        <LightTd>
          {/* Wanted is spelled out only when the range disagrees with itself: the switch alone can
            show that state but not its size, and hovering for a tooltip is a poor way to find out. */}
          <MetaList
              style={{ color: 'var(--ink-3)', fontSize: 'var(--mantine-font-size-sm)' }}
              items={[
                plural(total, { one: '# chapter', other: '# chapters' }),
                t`${downloadedCount} downloaded`,
                watchedCount > 0 && <Trans key="watched">{watchedCount} watched</Trans>,
                readCount > 0 && <Trans key="read">{readCount} read</Trans>,
                mixed && <Trans key="wanted">{wantedCount} wanted</Trans>,
              ]}
          />
        </LightTd>
        <LightTd />
        <LightTd>
          {downloaded.length > 0 && (
              <div>
                <Text size="xs" fw={600} c="var(--ink-3)" mb={4}>
                  {watchedCount > 0 && readCount === 0
                      ? <Trans>Watched in the anime</Trans>
                      : readCount > 0 && watchedCount === 0
                          ? <Trans>Read</Trans>
                          : <Trans>Read or watched</Trans>}
                </Text>
                <ProgressBar
                    kind="read"
                    value={done}
                    max={downloaded.length}
                    tone={watchedCount > readCount ? 'anime' : undefined}
                    label={t`Reading progress`}
                />
              </div>
          )}
        </LightTd>
        <LightTd onClick={(e) => e.stopPropagation()}>
          <LightGroup gap={2} wrap="nowrap" justify="flex-end">
            {/* The menu goes last, in the chapter rows' menu column; without one the chevron keeps its slot. */}
            <HoverTooltip label={t`Expand`}>
              <LightActionIcon
                  variant="subtle"
                  color="var(--neutral)"
                  data-row-action=""
                  onClick={() => actions.toggleSpanFold(span.key)}
                  aria-label={t`Expand ${spanLabel}`}
              >
                <IconChevronDown size={19} />
              </LightActionIcon>
            </HoverTooltip>
            {readTracking ? (
                <LazyRowMenu
                    ariaLabel={t`Actions for ${spanLabel}`}
                    sheetTitle={spanLabel}
                    renderDropdown={() => (
                        <>
                          <Menu.Item
                              leftSection={<IconDeviceTv size={16} />}
                              onClick={() => actions.applyReadState(ids, 'watched')}
                          >
                            <Trans>Mark watched</Trans>
                          </Menu.Item>
                          <Menu.Item
                              leftSection={<IconEyeCheck size={16} />}
                              onClick={() => actions.applyReadState(ids, 'read')}
                          >
                            <Trans>Mark read</Trans>
                          </Menu.Item>
                          <Menu.Item
                              leftSection={<IconEyeOff size={16} />}
                              onClick={() => actions.applyReadState(ids, 'unread')}
                          >
                            <Trans>Mark unread</Trans>
                          </Menu.Item>
                          <Menu.Divider />
                          <Menu.Item
                              leftSection={<IconListCheck size={16} />}
                              onClick={() => actions.selectChapters(ids)}
                          >
                            <Trans>Select these chapters</Trans>
                          </Menu.Item>
                        </>
                    )}
                />
            ) : (
                <Box w={32} style={{ flex: 'none' }} aria-hidden />
            )}
          </LightGroup>
        </LightTd>
      </LightTr>
  )
})

export type VolumeStripKind = 'read' | 'watched' | 'downloaded' | 'active' | 'missing' | 'failed' | 'none' | 'removed' | 'unwanted'
const VOLUME_STRIP_ORDER: VolumeStripKind[] = [
  'read', 'watched', 'downloaded', 'active', 'missing', 'failed', 'none', 'removed', 'unwanted',
]
/** Past this many chapters one segment each gets too thin to see, so the strip shows runs instead. */
const VOLUME_STRIP_SEGMENT_LIMIT = 30

/** One mark per chapter, coloured like its status pill. The counts beside it carry the same facts as text. */
export function VolumeStrip({ kinds }: { kinds: VolumeStripKind[] }) {
  if (kinds.length <= VOLUME_STRIP_SEGMENT_LIMIT) {
    return (
        <span className="volume-strip" aria-hidden>
          {kinds.map((kind, i) => <i key={i} data-kind={kind} />)}
        </span>
    )
  }
  const counts = new Map<VolumeStripKind, number>()
  for (const kind of kinds) counts.set(kind, (counts.get(kind) ?? 0) + 1)
  return (
      <span className="volume-strip" aria-hidden>
        {VOLUME_STRIP_ORDER.filter((kind) => counts.has(kind)).map((kind) => (
            <i key={kind} data-kind={kind} style={{ flexGrow: counts.get(kind) }} />
        ))}
      </span>
  )
}

type ChapterVolumeRowProps = {
  group: VolumeGroup
  collapsed: boolean
  /** Folded because all of it is read or watched: one line that says so. */
  done?: boolean
  /** Rows stand as a phone's list, so that line is a short one. */
  asList?: boolean
  readProgress: ReadonlyMap<number, ChapterProgressDto>
  /** Where each of the volume's chapters stands in the download queue, for the strip and the counts. */
  queueStates: ReadonlyMap<number, VolumeQueueState>
  /** The series' anime adaptations. The heading names each one that covers any of its chapters. */
  seasons: readonly AnimeRange[]
  readTracking: boolean
  /** How many of Chapter, Released and Title show; the heading takes all their room. */
  nameSpan: number
  /** How many of Source and Status show; the progress spans them. */
  progressSpan: number
  /** Every column the table shows, for the gap row. */
  columnCount: number
  /** Leaves a gap above the heading, so each volume reads as its own block. Off for a page's first row. */
  gapBefore: boolean
  canEditMetadata: boolean
  canDownload: boolean
  downloadDisabled: boolean
  wantedPending: boolean
  downloadPending: boolean
  /** Set in select mode: the heading's switch becomes a tick box for all of its chapters. */
  picked?: PickedState
  actions: ChapterVolumeRowActions
  rowIndex?: number
  pinned?: boolean
}

/**
 * The heading over one volume's chapters: its name, a strip with one mark per chapter, its counts,
 * and the bulk actions for them. Folds the volume on click and sticks under the toolbar while its
 * chapters scroll. Every action takes the group's chapters, so it reuses the same bulk handlers the
 * selection bar calls. Its cells span columns, so the positional column rules skip this row.
 */
export const ChapterVolumeRow = memo(function ChapterVolumeRow({
  group,
  collapsed,
  done = false,
  asList = false,
  readProgress,
  queueStates,
  seasons,
  readTracking,
  nameSpan,
  progressSpan,
  columnCount,
  gapBefore,
  canEditMetadata,
  canDownload,
  downloadDisabled,
  wantedPending,
  downloadPending,
  picked,
  actions,
  rowIndex,
  pinned = false,
}: ChapterVolumeRowProps) {
  const { t } = useLingui()
  const { volume, chapters, key } = group
  const total = chapters.length
  const ids: number[] = []
  const downloadIds: number[] = []
  const kinds: VolumeStripKind[] = []
  let downloadedCount = 0
  let readCount = 0
  let watchedCount = 0
  let queuedCount = 0
  let failedCount = 0
  let fileMissingCount = 0
  let notWantedCount = 0
  let removedCount = 0
  let wantedCount = 0
  let minNum = Infinity
  let maxNum = -Infinity

  for (const c of chapters) {
    ids.push(c.id)
    if (c.wanted) wantedCount++
    if (c.number !== null) {
      if (c.number < minNum) minNum = c.number
      if (c.number > maxNum) maxNum = c.number
    }
    const isDownloaded = c.hasFile && !c.fileMissing
    if (isDownloaded) downloadedCount++
    const st = readStateOf(readProgress.get(c.id))
    const isWatched = st.watched
    const isRead = isDownloaded && !isWatched && st.read
    if (isWatched) watchedCount++
    if (isRead) readCount++
    const queued = queueStates.get(c.id)
    if (queued === 'active') queuedCount++
    else if (queued === 'failed') failedCount++
    if (c.hasFile && c.fileMissing) fileMissingCount++
    if (!c.wanted && !c.hasFile) notWantedCount++
    if (c.wanted && !c.hasFile && c.fileRemovedAt) removedCount++
    // The same rule as the series' "Download wanted": wanted, no file, not removed on purpose and not
    // in the queue at all. A failed one is retried from its own row.
    if (c.wanted && !c.hasFile && !c.fileRemovedAt && queued === undefined) downloadIds.push(c.id)

    if (queued === 'failed') kinds.push('failed')
    else if (queued === 'active') kinds.push('active')
    else if (c.hasFile && c.fileMissing) kinds.push('missing')
    else if (readTracking && isWatched) kinds.push('watched')
    else if (c.hasFile) kinds.push(readTracking && isRead ? 'read' : 'downloaded')
    else if (!c.wanted) kinds.push('unwanted')
    else kinds.push(c.fileRemovedAt ? 'removed' : 'none')
  }

  // Named missingCount so the tooltip keeps its existing translations.
  const missingCount = downloadIds.length
  const hasNumbers = minNum !== Infinity
  const covering = hasNumbers
      ? seasons.filter((s) => chapters.some((c) => c.number !== null && c.number >= s.from && c.number <= s.to))
      : []
  const name = volume === null ? t`No volume` : t`Volume ${volume}`
  const allWanted = wantedCount === total
  const mixed = wantedCount > 0 && !allWanted
  const toggle = () => actions.toggleVolume(key)
  const rangeId = useId()
  const finishedCount = done ? finishedChapterCount(chapters, readProgress) : 0

  const progress = done ? (
      <span className="chapter-volume-done">
        {asList
            ? watchedCount === finishedCount
                ? t`${watchedCount} watched`
                : watchedCount === 0 ? t`${finishedCount} read` : t`${finishedCount} read or watched`
            : watchedCount === finishedCount
            ? plural(finishedCount, { one: '# chapter, watched', other: '# chapters, all watched' })
            : watchedCount === 0
                ? plural(finishedCount, { one: '# chapter, read', other: '# chapters, all read' })
                : plural(finishedCount, { one: '# chapter, read or watched', other: '# chapters, all read or watched' })}
      </span>
  ) : (
      <div className="chapter-volume-progress-inner">
        <VolumeStrip kinds={kinds} />
        <MetaList
            className="chapter-volume-counts"
            items={[
              // A span, so the space after the bold count survives the list item's flex layout.
              <span key="downloaded"><Trans><strong>{downloadedCount}/{total}</strong> downloaded</Trans></span>,
              readTracking && readCount > 0 && <Trans key="read">{readCount} read</Trans>,
              readTracking && watchedCount > 0 && <Trans key="watched">{watchedCount} watched</Trans>,
              queuedCount > 0 && <Trans key="queued">{queuedCount} queued</Trans>,
              fileMissingCount > 0 && (
                  <span key="missing" className="chapter-volume-count-warn">
                    {plural(fileMissingCount, { one: '# file missing', other: '# files missing' })}
                  </span>
              ),
              failedCount > 0 && (
                  <span key="failed" className="chapter-volume-count-danger">
                    <Trans>{failedCount} failed</Trans>
                  </span>
              ),
              removedCount > 0 && <Trans key="removed">{removedCount} removed</Trans>,
              notWantedCount > 0 && <Trans key="unwanted">{notWantedCount} not wanted</Trans>,
            ]}
        />
      </div>
  )

  return (
      <>
      {gapBefore && (
          <tr className="chapter-volume-gap" aria-hidden>
            <td colSpan={columnCount} />
          </tr>
      )}
      <LightTr
          data-row-idx={rowIndex}
          data-pinned-volume={pinned ? 'true' : undefined}
          data-done={done || undefined}
          className="chapter-volume-row"
      >
        <LightTd onClick={(e) => e.stopPropagation()}>
          {picked ? (
              <LightCheckbox
                  checked={picked === 'all'}
                  indeterminate={picked === 'some'}
                  aria-label={t`Select ${name}`}
                  onChange={() => actions.togglePicks(ids)}
              />
          ) : (
              <HoverTooltip
                  label={
                    mixed
                        ? plural(total, {
                            one: `${wantedCount} of # chapter wanted. Click to want all.`,
                            other: `${wantedCount} of # chapters wanted. Click to want all.`,
                          })
                        : allWanted
                            ? plural(total, { one: 'All # chapter wanted', other: 'All # chapters wanted' })
                            : plural(total, { one: 'None of the # chapter wanted', other: 'None of the # chapters wanted' })
                  }
              >
                <LightSwitch
                    checked={allWanted}
                    trackClassName={mixed ? 'chapter-span-wanted-mixed' : undefined}
                    thumbIcon={mixed ? <IconMinus size={10} /> : undefined}
                    aria-label={plural(total, {
                      one: `Wanted for ${name}: ${wantedCount} of # chapter`,
                      other: `Wanted for ${name}: ${wantedCount} of # chapters`,
                    })}
                    disabled={!canEditMetadata || wantedPending}
                    onChange={(e) => actions.applyWanted(ids, e.currentTarget.checked)}
                />
              </HoverTooltip>
          )}
        </LightTd>
        <LightTd colSpan={nameSpan} className="chapter-volume-name">
          <div className="chapter-volume-name-row">
            <div
                className="chapter-volume-toggle"
                aria-expanded={!collapsed}
                aria-label={collapsed ? t`Expand ${name}` : t`Collapse ${name}`}
                aria-describedby={hasNumbers ? rangeId : undefined}
                {...pressable(toggle)}
            >
              <IconChevronRight size={16} className="chapter-volume-chevron" />
              <span className="chapter-volume-title">{name}</span>
              {hasNumbers && (
                  <span id={rangeId} className="chapter-volume-range">
                    {chapterRangeLabel(minNum, maxNum)}
                  </span>
              )}
            </div>
            {covering.map((season) => (
                <LightBadge
                    key={season.key}
                    color="var(--anime)"
                    leftSection={<IconDeviceTv size={12} />}
                    className="chapter-volume-season"
                >
                  {season.label}
                </LightBadge>
            ))}
          </div>
          {progressSpan === 0 && progress}
        </LightTd>
        {progressSpan > 0 && (
            <LightTd colSpan={progressSpan} className="chapter-volume-progress">
              {progress}
            </LightTd>
        )}
        <LightTd className="chapter-volume-actions" onClick={(e) => e.stopPropagation()}>
          <LightGroup gap={2} wrap="nowrap" justify="flex-end">
            {canDownload ? (
                <HoverTooltip label={missingCount > 0 ? t`Download ${missingCount} missing` : t`Nothing to download`}>
                  {missingCount > 0 ? (
                      <Button
                          variant="default"
                          size="compact-sm"
                          leftSection={<IconDownload size={16} />}
                          aria-label={plural(missingCount, {
                            one: `Download # missing chapter in ${name}`,
                            other: `Download # missing chapters in ${name}`,
                          })}
                          disabled={downloadDisabled}
                          loading={downloadPending}
                          onClick={() => actions.download(downloadIds)}
                      >
                        {missingCount}
                      </Button>
                  ) : (
                      <LightActionIcon
                          variant="subtle"
                          color="var(--neutral)"
                          data-row-action=""
                          aria-label={t`Nothing to download in ${name}`}
                          disabled
                      >
                        <IconDownload size={19} />
                      </LightActionIcon>
                  )}
                </HoverTooltip>
            ) : (
                <Box w={32} style={{ flex: 'none' }} aria-hidden />
            )}
            <LazyRowMenu
                ariaLabel={t`Actions for ${name}`}
                sheetTitle={name}
                renderDropdown={() => (
                    <>
                      {readTracking && (
                          <>
                            <Menu.Item
                                leftSection={<IconEyeCheck size={16} />}
                                onClick={() => actions.applyReadState(ids, 'read')}
                            >
                              <Trans>Mark read</Trans>
                            </Menu.Item>
                            <Menu.Item
                                leftSection={<IconEyeOff size={16} />}
                                onClick={() => actions.applyReadState(ids, 'unread')}
                            >
                              <Trans>Mark unread</Trans>
                            </Menu.Item>
                            <Menu.Divider />
                          </>
                      )}
                      <Menu.Item leftSection={<IconListCheck size={16} />} onClick={() => actions.selectChapters(ids)}>
                        <Trans>Select these chapters</Trans>
                      </Menu.Item>
                    </>
                )}
            />
          </LightGroup>
        </LightTd>
      </LightTr>
      </>
  )
})

/**
 * Stand-in rows while the chapter list loads or the real rows render. One bar per real cell, so the
 * columns keep their widths and the narrow-screen layout, which places cells by position, still applies.
 */
export function ChapterRowSkeletons({ count }: { count: number }) {
  return Array.from({ length: count }, (_, i) => (
      <Table.Tr key={i} aria-hidden>
        <Table.Td><Skeleton h={16} w={30} radius="xl" /></Table.Td>
        <Table.Td><Skeleton h={14} w={72} /></Table.Td>
        <Table.Td className="chapter-released"><Skeleton h={14} w={78} /></Table.Td>
        <Table.Td><Skeleton h={14} w="60%" /></Table.Td>
        <Table.Td><Skeleton h={18} w={64} radius="sm" /></Table.Td>
        <Table.Td><Skeleton h={18} w={92} radius="sm" /></Table.Td>
        <Table.Td><Skeleton h={18} w={52} ml="auto" /></Table.Td>
      </Table.Tr>
  ))
}

/**
 * Mounts a long list of rows a chunk at a time, so filling the table never blocks for the whole
 * list at once. Only the first fill is chunked: later changes render in one go, and sorting an
 * "All" page only reorders rows that are already mounted, which the row memo makes cheap.
 */
export function ChunkedRows<T>({ rows, chunk = 100, children }: {
  rows: T[]
  chunk?: number
  children: (rows: T[]) => ReactNode
}) {
  const [limit, setLimit] = useState(() => (rows.length > chunk ? chunk : Infinity))
  useEffect(() => {
    if (limit === Infinity) return
    if (limit >= rows.length) setLimit(Infinity)
    else startTransition(() => setLimit(limit + chunk))
  }, [limit, rows.length, chunk])
  return children(limit >= rows.length ? rows : rows.slice(0, limit))
}

/** The row's note count. It opens the notes in a dropdown under itself, or the bottom sheet on a phone. */
function ChapterNotesCount({
  chapter,
  counts,
  name,
  spoilerGuard,
  onOpenSheet,
}: {
  chapter: ChapterDto
  counts: NoteCountDto
  name: string
  spoilerGuard: boolean
  onOpenSheet: (id: number) => void
}) {
  const { t } = useLingui()
  const phone = usePhoneWidth()
  const [opened, setOpened] = useState(false)
  // A note's delete confirmation sits outside the dropdown, so the popover holds still under it.
  const [dialogOpen, setDialogOpen] = useState(false)
  const layer = useMemo(() => ({ onDialogChange: setDialogOpen }), [])
  const { mine, shared } = counts
  const label = t`Notes on ${name}: ${mine} yours, ${shared} shared`
  const button = (
    <button
      type="button"
      className="chapter-notes-button"
      aria-label={label}
      onClick={() => (phone ? onOpenSheet(chapter.id) : setOpened((open) => !open))}
    >
      {mine > 0 && (
        <span className="chapter-notes-count" data-kind="mine">
          <IconNote size={16} />
          {mine}
        </span>
      )}
      {shared > 0 && (
        <span className="chapter-notes-count" data-kind="shared">
          <IconUsers size={16} />
          {shared}
        </span>
      )}
    </button>
  )
  if (phone) {
    return (
      <HoverTooltip label={label}>
        {button}
      </HoverTooltip>
    )
  }
  return (
    <Popover
      opened={opened}
      onChange={setOpened}
      width={460}
      position="bottom-end"
      offset={4}
      shadow="lg"
      returnFocus
      closeOnClickOutside={!dialogOpen}
      closeOnEscape={!dialogOpen}
    >
      <HoverTooltip label={label}>
        <Popover.Target>{button}</Popover.Target>
      </HoverTooltip>
      {opened && (
        <Suspense fallback={null}>
          <NoteDialogLayerContext.Provider value={layer}>
            <LazyChapterNotesDropdown
              chapterId={chapter.id}
              seriesId={chapter.seriesId}
              chapterLabel={name}
              spoilerGuard={spoilerGuard}
              onClose={() => setOpened(false)}
            />
          </NoteDialogLayerContext.Provider>
        </Suspense>
      )}
    </Popover>
  )
}
