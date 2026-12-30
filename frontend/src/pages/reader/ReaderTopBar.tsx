import '../../styles/reader'
import { memo, type ReactNode } from 'react'
import { ActionIcon, Divider, Group, Text } from '@mantine/core'
import { Link } from 'react-router-dom'
import { plural } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import type { ReaderManifest } from '../../api/reader'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { Tooltip } from '../../components/ui/Tooltip'
import { serverChapterLabel } from '../../format'
import { IconArrowLeft, IconBookmark, IconBookmarkFilled, IconEyeOff, IconNote, IconSquareHalf } from '../../lib/icons'
import { inert, useKeyLabel, type BarBookmark, type BarEnhance, type BarNotes } from './barParts'
import { setCompareHeld, useCompareHeld } from './compareHold'
import { useEnhanceEngine } from './enhanceRuntime'
import type { ReaderPrefs } from './prefs'
import { isPendingPhase, useEnhancePhaseLabel } from './ServerEnhanceStatus'
import { useReaderBack } from './useReaderBack'

/** What stands in the top bar. Not told the page, so turning one draws nothing here. */
export default memo(function ReaderTopBar({
  manifest,
  prefs,
  readingCounted,
  incognito,
  bookmark,
  notes,
  enhance,
  status,
}: {
  manifest: ReaderManifest
  prefs: ReaderPrefs
  readingCounted: boolean
  incognito: boolean
  bookmark: BarBookmark
  notes: BarNotes
  enhance: BarEnhance
  /** Stands before the notes button. */
  status?: ReactNode
}) {
  const { t } = useLingui()
  const withKey = useKeyLabel(prefs.direction === 'rtl')
  const back = useReaderBack(manifest.seriesId)
  const noteCount = notes.count
  const enhanceOn = prefs.enhance !== 'off'
  const engineStatus = useEnhanceEngine(enhanceOn).status
  const compareHeld = useCompareHeld()
  const phaseLabel = useEnhancePhaseLabel()
  const phaseShort = enhance.phase
    ? {
        queued: t`Waiting`,
        working: t`Upscaling`,
        loading: t`Loading`,
        done: t`Upscaled`,
        failed: t`Not upscaled`,
      }[enhance.phase]
    : null

  // How much of the series is left, on the same footing as the series page: downloaded chapters as
  // the denominator, completed ones as the numerator.
  const chaptersRead = Math.min(
    manifest.seriesChapterCount,
    manifest.seriesReadCount + (readingCounted ? 1 : 0),
  )
  // Only worth saying when the series is longer than what's on disk; otherwise it just repeats the
  // denominator next to it.
  const moreInSeries = manifest.seriesWantedCount > manifest.seriesChapterCount
  const { seriesChapterCount, seriesWantedCount } = manifest
  const seriesProgressTooltip = moreInSeries
    ? t`${chaptersRead} of ${seriesChapterCount} downloaded chapters read, ${seriesWantedCount} in the series`
    : t`${chaptersRead} of ${seriesChapterCount} downloaded chapters read`

  return (
    <Group gap="var(--reader-top-gap)" wrap="nowrap" px={{ base: 'xs', xs: 'md' }} h="100%">
      <ActionIcon
        component={Link}
        to={back.to}
        onClick={back.onClick}
        variant="subtle"
        color="gray"
        aria-label={back.label}
      >
        <IconArrowLeft size={20} />
      </ActionIcon>
      <div style={{ minWidth: 0, flex: 1 }}>
        <Text fz="var(--type-body)" fw={600} truncate>
          {manifest.seriesTitle}
        </Text>
        <Group gap={8} wrap="nowrap" align="center" className="reader-bar-subtitle" style={{ minWidth: 0 }}>
          <Text fz="xs" c="var(--ink-3)" style={{ whiteSpace: 'nowrap', flexShrink: 0 }}>
            {serverChapterLabel(manifest.label)}
          </Text>
          {manifest.seriesChapterCount > 0 && (
            <Tooltip label={seriesProgressTooltip}>
              {/* The series meter, not the page one: the bottom bar's slider is this chapter. */}
              <Group gap={6} wrap="nowrap" align="center" className="reader-series-readout" style={{ minWidth: 0 }}>
                <Divider orientation="vertical" mr={2} />
                {/* On a phone the count says what it counts instead: the word and a bare count
                    ran under the notes button. */}
                <Text
                  fz="xs"
                  c="var(--ink-2)"
                  fw={600}
                  visibleFrom="xs"
                  hiddenFrom="sm"
                  style={{ whiteSpace: 'nowrap' }}
                >
                  <Trans>Series</Trans>
                </Text>
                <Text fz="xs" c="var(--ink-2)" fw={600} visibleFrom="sm" style={{ whiteSpace: 'nowrap' }}>
                  <Trans>Series progress</Trans>
                </Text>
                <ProgressBar
                  kind="read"
                  value={chaptersRead}
                  max={manifest.seriesChapterCount}
                  size={3}
                  className="reader-series-meter"
                />
                <Text fz="xs" c="var(--ink-3)" hiddenFrom="xs" className="tnum" style={{ whiteSpace: 'nowrap' }}>
                  {chaptersRead < seriesChapterCount ? (
                    plural(seriesChapterCount, {
                      one: `${chaptersRead}/# read`,
                      other: `${chaptersRead}/# read`,
                    })
                  ) : (
                    <Plural value={seriesChapterCount} one="all # read" other="all # read" />
                  )}
                </Text>
                <Text fz="xs" c="var(--ink-3)" visibleFrom="xs" truncate className="tnum">
                  {chaptersRead < seriesChapterCount ? (
                    plural(seriesChapterCount, {
                      one: `${chaptersRead} of # read`,
                      other: `${chaptersRead} of # read`,
                    })
                  ) : (
                    <Plural value={seriesChapterCount} one="all # read" other="all # read" />
                  )}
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
      </div>
      {enhanceOn && (enhance.server || (engineStatus !== 'unsupported' && engineStatus !== 'broken')) && (
        <Group gap={6} wrap="nowrap" className="reader-compare" data-phase={enhance.phase ?? undefined}>
          {phaseShort && (
            <Text visibleFrom="sm" fz="xs" c="var(--ink-3)" className="reader-compare-phase" aria-hidden>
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
              style={{ touchAction: 'none', userSelect: 'none', WebkitTouchCallout: 'none' }}
              onPointerDown={(event) => {
                event.currentTarget.setPointerCapture?.(event.pointerId)
                setCompareHeld(true)
              }}
              onPointerUp={() => setCompareHeld(false)}
              onPointerCancel={() => setCompareHeld(false)}
              onLostPointerCapture={() => setCompareHeld(false)}
              onPointerLeave={() => setCompareHeld(false)}
              onKeyDown={(event) => {
                if ((event.key === ' ' || event.key === 'Enter') && !event.repeat) {
                  event.preventDefault()
                  setCompareHeld(true)
                }
              }}
              onKeyUp={(event) => {
                if (event.key === ' ' || event.key === 'Enter') setCompareHeld(false)
              }}
              onBlur={() => setCompareHeld(false)}
              onContextMenu={(event) => event.preventDefault()}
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
