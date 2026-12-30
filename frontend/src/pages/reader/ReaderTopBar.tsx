import '../../styles/reader'
import { memo, useMemo, type ReactNode } from 'react'
import { ActionIcon, Divider, Group, Text } from '@mantine/core'
import { Link } from 'react-router-dom'
import { plural } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import type { ReaderManifest } from '../../api/reader'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { Tooltip } from '../../components/ui/Tooltip'
import { serverChapterLabel } from '../../format'
import { repeatsNumber } from '../../lib/chapterTitle'
import {
  IconArrowLeft,
  IconBookmark,
  IconBookmarkFilled,
  IconChevronDown,
  IconEyeOff,
  IconNote,
  IconSquareHalf,
} from '../../lib/icons'
import { inert, useKeyLabel, usePhaseName, type BarBookmark, type BarChapters, type BarEnhance, type BarNotes } from './barParts'
import ChapterListWindow from './ChapterListWindow'
import { COMPARE_STYLE, compareHandlers, useCompareHeld } from './compareHold'
import { useEnhanceEngine } from './enhanceRuntime'
import type { ReaderPrefs } from './prefs'
import { isPendingPhase, useEnhancePhaseLabel } from './ServerEnhanceStatus'
import { useReaderBack } from './useReaderBack'

interface SeriesRead {
  manifest: ReaderManifest
  readingCounted: boolean
}

/** Chapters read of those on disk, on the same footing as the series page, with the one on screen once it is finished. */
function chaptersReadOf({ manifest, readingCounted }: SeriesRead): number {
  return Math.min(manifest.seriesChapterCount, manifest.seriesReadCount + (readingCounted ? 1 : 0))
}

function ReadCount(props: SeriesRead) {
  const { t } = useLingui()
  const chaptersRead = chaptersReadOf(props)
  const { seriesChapterCount } = props.manifest
  if (seriesChapterCount <= 0) return null
  return chaptersRead < seriesChapterCount ? (
    t`${plural(seriesChapterCount, {
      one: `${chaptersRead} of # read`,
      other: `${chaptersRead} of # read`,
    })}`
  ) : (
    <Plural value={seriesChapterCount} one="all # read" other="all # read" />
  )
}

/** The series and its chapter, as the button that opens the chapter list. */
function ChapterTitle({
  manifest,
  readingCounted,
  phone,
  chapters,
  children,
}: SeriesRead & {
  phone: boolean
  chapters: BarChapters
  /** The line under the series title. */
  children: ReactNode
}) {
  const { here } = chapters
  // Read only while the list is open, so a page turn draws nothing here.
  const place = useMemo(() => (here ? { page: here.page + 1, pageCount: manifest.pageCount } : null), [here, manifest.pageCount])
  return (
    <div className="reader-title-slot">
      <ChapterListWindow
        opened={chapters.opened}
        onOpen={chapters.onOpen}
        onClose={chapters.onClose}
        onChoose={chapters.onChoose}
        seriesId={manifest.seriesId}
        chapterId={manifest.chapterId}
        here={place}
        phone={phone}
        count={<ReadCount manifest={manifest} readingCounted={readingCounted} />}
      >
        <span className="reader-title-name">
          <Text component="span" fz="var(--type-body)" fw={600} truncate>
            {manifest.seriesTitle}
          </Text>
          <IconChevronDown size={16} className="reader-title-caret" aria-hidden />
        </span>
        {children}
      </ChapterListWindow>
    </div>
  )
}

function BackLink({ seriesId }: { seriesId: number }) {
  const back = useReaderBack(seriesId)
  return (
    <ActionIcon component={Link} to={back.to} onClick={back.onClick} variant="subtle" color="gray" aria-label={back.label}>
      <IconArrowLeft size={20} />
    </ActionIcon>
  )
}

/** A phone's top bar only says where you are. What acts on the page stands at the foot, in reach of a thumb. */
export const ReaderTopBarPhone = memo(function ReaderTopBarPhone({
  manifest,
  readingCounted,
  incognito,
  chapters,
  status,
}: SeriesRead & { incognito: boolean; chapters: BarChapters; status?: ReactNode }) {
  const { t } = useLingui()
  const label = serverChapterLabel(manifest.label)
  const title = manifest.title && manifest.title !== label && !repeatsNumber(manifest.title, manifest.number) ? manifest.title : null
  return (
    <Group gap="var(--reader-top-gap)" wrap="nowrap" px="xs" h="100%">
      <BackLink seriesId={manifest.seriesId} />
      <ChapterTitle manifest={manifest} readingCounted={readingCounted} phone chapters={chapters}>
        <span className="reader-title-chapter">
          {incognito && <IconEyeOff size={16} role="img" aria-label={t`Incognito, this session isn't being recorded`} />}
          <span>{label}</span>
          {title && <span className="reader-title-own">{title}</span>}
        </span>
      </ChapterTitle>
      {status}
    </Group>
  )
})

/** What stands in the top bar. Not told the page, so turning one draws nothing here. */
export default memo(function ReaderTopBar({
  manifest,
  prefs,
  readingCounted,
  incognito,
  chapters,
  bookmark,
  notes,
  enhance,
  status,
}: SeriesRead & {
  prefs: ReaderPrefs
  incognito: boolean
  chapters: BarChapters
  bookmark: BarBookmark
  notes: BarNotes
  enhance: BarEnhance
  /** Stands before the notes button. */
  status?: ReactNode
}) {
  const { t } = useLingui()
  const withKey = useKeyLabel(prefs.direction === 'rtl')
  const noteCount = notes.count
  const enhanceOn = prefs.enhance !== 'off'
  const engineStatus = useEnhanceEngine(enhanceOn).status
  const compareHeld = useCompareHeld()
  const phaseLabel = useEnhancePhaseLabel()
  const phaseShort = usePhaseName()(enhance.phase)

  const chaptersRead = chaptersReadOf({ manifest, readingCounted })
  // Only worth saying when the series is longer than what's on disk; otherwise it just repeats the
  // denominator next to it.
  const moreInSeries = manifest.seriesWantedCount > manifest.seriesChapterCount
  const { seriesChapterCount, seriesWantedCount } = manifest
  const seriesProgressTooltip = moreInSeries
    ? t`${chaptersRead} of ${seriesChapterCount} downloaded chapters read, ${seriesWantedCount} in the series`
    : t`${chaptersRead} of ${seriesChapterCount} downloaded chapters read`

  return (
    <Group gap="var(--reader-top-gap)" wrap="nowrap" px="md" h="100%">
      <BackLink seriesId={manifest.seriesId} />
      <ChapterTitle manifest={manifest} readingCounted={readingCounted} phone={false} chapters={chapters}>
        <Group gap={8} wrap="nowrap" align="center" style={{ minWidth: 0 }}>
          <Text component="span" fz="xs" c="var(--ink-3)" style={{ whiteSpace: 'nowrap', flexShrink: 0 }}>
            {serverChapterLabel(manifest.label)}
          </Text>
          {manifest.seriesChapterCount > 0 && (
            <Tooltip label={seriesProgressTooltip}>
              {/* The series meter, not the page one: the bottom bar's slider is this chapter. */}
              <Group gap={6} wrap="nowrap" align="center" style={{ minWidth: 0 }}>
                <Divider orientation="vertical" mr={2} />
                <Text component="span" fz="xs" c="var(--ink-2)" fw={600} style={{ whiteSpace: 'nowrap' }}>
                  <Trans>Series progress</Trans>
                </Text>
                <ProgressBar
                  kind="read"
                  value={chaptersRead}
                  max={manifest.seriesChapterCount}
                  size={3}
                  className="reader-series-meter"
                />
                <Text component="span" fz="xs" c="var(--ink-3)" truncate className="tnum">
                  <ReadCount manifest={manifest} readingCounted={readingCounted} />
                  {moreInSeries && (
                    <>
                      {', '}
                      <Plural value={seriesWantedCount} one="# in series" other="# in series" />
                    </>
                  )}
                </Text>
              </Group>
            </Tooltip>
          )}
        </Group>
      </ChapterTitle>
      {enhanceOn && (enhance.server || (engineStatus !== 'unsupported' && engineStatus !== 'broken')) && (
        <Group gap={6} wrap="nowrap" className="reader-compare" data-phase={enhance.phase ?? undefined}>
          {phaseShort && (
            <Text fz="xs" c="var(--ink-3)" className="reader-compare-phase" aria-hidden>
              {phaseShort}
            </Text>
          )}
          <Tooltip
            label={
              enhance.phase ? (
                <>
                  <div>{phaseLabel(enhance.phase)}</div>
                  <div>{withKey(t`Hold to compare with the original`, 'reader.compare')}</div>
                </>
              ) : (
                withKey(t`Hold to compare with the original`, 'reader.compare')
              )
            }
          >
            <ActionIcon
              className="reader-compare-button"
              data-busy={isPendingPhase(enhance.phase) || undefined}
              variant={compareHeld ? 'light' : 'subtle'}
              color="gray"
              aria-label={t`Hold to compare`}
              aria-pressed={compareHeld}
              style={COMPARE_STYLE}
              {...compareHandlers}
            >
              <IconSquareHalf size={20} />
            </ActionIcon>
          </Tooltip>
        </Group>
      )}
      {incognito && (
        <Tooltip label={t`Incognito, this session isn't being recorded`}>
          <IconEyeOff size={20} opacity={0.7} />
        </Tooltip>
      )}
      {status}
      <Tooltip label={t`Notes`}>
        <ActionIcon
          variant={notes.open ? 'light' : 'subtle'}
          color="gray"
          w="auto"
          miw={28}
          px={noteCount > 0 ? 6 : 0}
          onClick={notes.onToggle}
          aria-label={noteCount > 0 ? t`Notes (${noteCount})` : t`Notes`}
          aria-expanded={notes.open}
        >
          <IconNote size={20} />
          {noteCount > 0 && (
            <span className="tnum" style={{ marginInlineStart: 4, fontSize: 'var(--type-micro)' }}>
              {noteCount}
            </span>
          )}
        </ActionIcon>
      </Tooltip>
      <Tooltip
        label={
          bookmark.disabled
            ? t`Bookmarks need a connection`
            : bookmark.on
              ? t`Remove bookmark`
              : t`Bookmark this page`
        }
      >
        <ActionIcon
          variant="subtle"
          color={bookmark.on ? 'var(--brand)' : 'gray'}
          {...inert(bookmark.disabled, bookmark.onToggle)}
          aria-label={t`Toggle bookmark`}
        >
          {bookmark.on ? <IconBookmarkFilled size={20} /> : <IconBookmark size={20} />}
        </ActionIcon>
      </Tooltip>
    </Group>
  )
})
