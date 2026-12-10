import { useEffect, useMemo, useRef, useState } from 'react'
import {
  ActionIcon,
  Badge,
  Box,
  Button,
  Group,
  Image,
  Modal,
  ScrollArea,
  Select,
  Skeleton,
  Stack,
  Switch,
  Text,
  Tooltip,
  UnstyledButton,
  VisuallyHidden,
} from '@mantine/core'
import {
  IconChevronDown,
  IconChevronLeft,
  IconChevronRight,
  IconChevronUp,
  IconGripVertical,
  IconPhotoCheck,
  IconRefresh,
  IconX,
} from '../lib/icons'
import { notifications } from '../lib/toast'
import {
  useChapters,
  useDownloadChapterFrom,
  useRedownloadFromSource,
  useReorderMappings,
  useSaveSourcePriority,
  useSourceCompare,
  useSourcePriority,
  useSources,
  useStartSourceCompare,
} from '../api/hooks'
import { useAuth } from '../auth/AuthProvider'
import type { ComparePanel, ComparePanelQualityDto } from '../api/types'
import { Trans, useLingui } from '@lingui/react/macro'
import { t as now, plural } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { QUALITY_TIER_COLOR, QUALITY_TIER_LABELS, upgradeReasonLabel } from '../api/upgrades'
import type { QualityTierName } from '../api/upgrades'
import { formatBytes } from '../format'
import { useLabel } from '../i18n-context'
import { MetaList } from './ui/MetaList'
import { Note } from './ui/Note'
import { Callout } from './ui/Callout'
import { ModalFooter, ModalHeading, ModalNote } from './ui/ModalShell'

const COLUMN_WIDTH = 300

/** "Aggregator, 969px", or just the tier when no page width could be measured for this column. */
function tierWidthLabel(
  renderLabel: (m: MessageDescriptor) => string,
  tier: QualityTierName,
  width: number | null,
): string {
  const tierLabel = renderLabel(QUALITY_TIER_LABELS[tier])
  return width != null ? now`${tierLabel}, ${width}px` : tierLabel
}

/** "Current: Aggregator 969px, score 0" for the pick-mode header, from whichever parts are known. */
function currentQualityText(
  renderLabel: (m: MessageDescriptor) => string,
  tier: QualityTierName,
  width: number | null,
  score: number | null,
): string {
  const tierLabel = renderLabel(QUALITY_TIER_LABELS[tier])
  if (width != null && score != null) return now`Current: ${tierLabel} ${width}px, score ${score}`
  if (width != null) return now`Current: ${tierLabel} ${width}px`
  if (score != null) return now`Current: ${tierLabel}, score ${score}`
  return now`Current: ${tierLabel}`
}

/** The chapter a `pick` run is about: one fixed chapter, re-fetched from whichever panel wins. */
export interface PickChapter {
  id: number
  number: number
  label: string
  /** What the file on disk came from, so its panel can say so. Null for imports and torrents. */
  currentSourceName: string | null
}

/**
 * Side-by-side view of the same chapter as each of a series' sources scans it, with the columns
 * draggable into a preference order that is written back as this series' source priority.
 *
 * In `pick` mode the same grid answers a narrower question: this one chapter came out badly, which
 * source has a better scan of it. Ranking is out of the way (no drag, no chapter picker, no save)
 * and each column offers to fetch that chapter from itself, overwriting the file.
 *
 * Source names are hidden by default: seeing "MangaDex" above a panel is exactly the kind of prior
 * that the comparison exists to get around. They reveal on the toggle, and after the order is saved.
 */
export function SourceCompareModal({
  seriesId,
  opened,
  onClose,
  mode = 'compare',
  chapter,
}: {
  seriesId: number
  opened: boolean
  onClose: () => void
  mode?: 'compare' | 'pick'
  chapter?: PickChapter
}) {
  const { can } = useAuth()
  const { t, i18n } = useLingui()
  const renderLabel = useLabel()
  const start = useStartSourceCompare()
  const isAdmin = can('Admin')
  // Only poll once the job exists: a GET that lands first answers 404, and a query with no data
  // never schedules another interval.
  const { data: snapshot } = useSourceCompare(seriesId, opened && start.isSuccess)
  const reorder = useReorderMappings()
  const { data: globalPriority } = useSourcePriority(opened && isAdmin)
  const saveGlobal = useSaveSourcePriority()
  const { data: chapters } = useChapters(seriesId, opened)
  const { data: allSources } = useSources()
  const redownload = useRedownloadFromSource()
  const downloadFrom = useDownloadChapterFrom()
  const pick = mode === 'pick' && chapter ? chapter : null
  const pickLabel = pick?.label ?? null

  const [order, setOrder] = useState<number[]>([])
  // Until the user drags something, failed panels are floated to the back. Seeding can't do it —
  // at seed time every panel is still listing — and a source whose pages nobody could see is never
  // the one you meant to rank first.
  const [ranked, setRanked] = useState(false)
  const [blind, setBlind] = useState(true)
  const [saved, setSaved] = useState(false)
  // Where the zoom overlay is looking: a cell in the grid, so it can walk sideways across
  // sources at the same page. A bare URL couldn't answer "what's the same page on the next one".
  const [zoom, setZoom] = useState<{ panel: number; page: number } | null>(null)

  // The real order only changes on drop. While dragging, columns are shifted purely visually
  // (transform) to open a gap; reordering the DOM mid-drag makes columns slide past the stationary
  // cursor and re-trigger, which feeds back on itself.
  const [dragFromIndex, setDragFromIndex] = useState<number | null>(null)
  const [hoverIndex, setHoverIndex] = useState<number | null>(null)
  const rowRef = useRef<HTMLDivElement>(null)

  // Each open is a fresh comparison — sources re-scan chapters and the previous run's files are gone.
  useEffect(() => {
    if (opened) {
      setBlind(true)
      setSaved(false)
      setZoom(null)
      setOrder([])
      setRanked(false)
      start.mutate({ seriesId, chapterNumber: pick?.number })
    }
    // start.mutate is stable; re-running this on every render would restart the job in a loop.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [opened, seriesId, pick?.number])

  // Seed the ranking from the server's order (current priority) once, then leave it to the user —
  // reseeding on every poll would undo a drag the moment the next panel finished fetching.
  useEffect(() => {
    if (snapshot && order.length === 0) {
      setOrder(snapshot.panels.map((p) => p.mappingId))
    }
  }, [snapshot, order.length])

  const signed = (n: number) => (n > 0 ? `+${i18n.number(n)}` : i18n.number(n))
  const upscaledNote = (width: number) => {
    const from = i18n.number(width)
    return t`The pages look enlarged from pages about ${from}px wide.`
  }
  const breakdown = (
    score: number,
    resolutionPoints: number,
    compressionPoints: number,
    bitsPerPixel: number | null,
    upscaledFrom: number | null,
  ) => {
    const resolution = signed(resolutionPoints)
    const compression = signed(compressionPoints)
    const formats = signed(score - resolutionPoints - compressionPoints)
    const bpp = bitsPerPixel != null ? i18n.number(bitsPerPixel, { maximumFractionDigits: 2 }) : null
    const from = upscaledFrom != null ? i18n.number(upscaledFrom) : null
    if (bpp !== null && from !== null) {
      return t`Resolution ${resolution}, compression ${compression}, formats ${formats}. ${bpp} bits per pixel, JPG equivalent. Resolution is scored at about ${from}px, the width the pages were enlarged from.`
    }
    if (bpp !== null) {
      return t`Resolution ${resolution}, compression ${compression}, formats ${formats}. ${bpp} bits per pixel, JPG equivalent.`
    }
    if (from !== null) {
      return t`Resolution ${resolution}, compression ${compression}, formats ${formats}. Resolution is scored at about ${from}px, the width the pages were enlarged from.`
    }
    return t`Resolution ${resolution}, compression ${compression}, formats ${formats}.`
  }
  const scoreBreakdown = (q: ComparePanelQualityDto) =>
    breakdown(q.score, q.resolutionPoints, q.compressionPoints, q.bitsPerPixel, q.upscaledFromWidth)

  /** Bytes across every page this source actually returned. Missing rows count for nothing. */
  const weightOf = (panel: ComparePanel) =>
    panel.pages.reduce((sum, page) => sum + (page?.bytes ?? 0), 0)

  /**
   * Starting order: heaviest first. Over the same pages, the source shipping more bytes is usually
   * the one that compressed them least, so this puts the likeliest winner in front instead of
   * whatever the old priority happened to be.
   *
   * Only applied once every panel has settled. Panels land one at a time, and re-sorting on each
   * arrival would have the columns dancing about while the user is trying to look at them.
   */
  const startingOrder = useMemo(() => {
    const list = [...(snapshot?.panels ?? [])]
    if (snapshot && !snapshot.running) {
      // Stable sort, so sources that tie keep the order the server sent them in.
      list.sort((a, b) => weightOf(b) - weightOf(a))
      return list
    }
    return [...list.filter((p) => p.status !== 'failed'), ...list.filter((p) => p.status === 'failed')]
  }, [snapshot])

  const blindLabels = useMemo(() => {
    // Lettered in the order the columns appear, so A is the heaviest. Keyed on the panel rather
    // than its rank, so dragging never renames a column mid-comparison.
    const labels = new Map<number, string>()
    startingOrder.forEach((p, i) => {
      const letter = String.fromCharCode(65 + i)
      labels.set(p.mappingId, t`Source ${letter}`)
    })
    return labels
    // `i18n.locale` is not read directly above, but `t` closes over the active catalogue, so this
    // has to be a dep or a language switch would keep handing back the previous letters' labels.
  }, [startingOrder, t, i18n.locale])

  const panels = useMemo(() => {
    if (!snapshot) return []
    // Until the user drags something, the weight order stands. After that their order is the only
    // one that matters, and re-sorting would undo the drag they just made.
    if (!ranked) return startingOrder

    const byId = new Map(snapshot.panels.map((p) => [p.mappingId, p]))
    const known = order.map((id) => byId.get(id)).filter((p): p is ComparePanel => p !== undefined)
    return [...known, ...snapshot.panels.filter((p) => !order.includes(p.mappingId))]
  }, [snapshot, order, ranked, startingOrder])

  // Every panel's quality carries the same Current* fields (the file on disk, not this source's
  // scan), so the first one that has them at all is as good as any other.
  const currentQuality = pick ? (panels.find((p) => p.quality?.currentTier != null)?.quality ?? null) : null
  const currentQualityLine =
    currentQuality?.currentTier != null
      ? currentQualityText(renderLabel, currentQuality.currentTier, currentQuality.currentWidth, currentQuality.currentScore)
      : null

  function handleRowDragOver(e: React.DragEvent) {
    e.preventDefault()
    if (dragFromIndex === null || !rowRef.current || panels.length === 0) return
    const rect = rowRef.current.getBoundingClientRect()
    const raw = Math.floor((e.clientX - rect.left) / COLUMN_WIDTH)
    setHoverIndex(Math.min(Math.max(raw, 0), panels.length - 1))
  }

  /** The touch and keyboard path to the same order the drag sets: one place left or right. */
  function moveColumn(from: number, delta: -1 | 1, name: string) {
    const to = from + delta
    if (to < 0 || to >= panels.length) return
    const next = panels.map((p) => p.mappingId)
    ;[next[from], next[to]] = [next[to], next[from]]
    setOrder(next)
    setRanked(true)
    // Keep focus on the moved column. At an end the pressed arrow turns disabled, so the other one takes it.
    const atEnd = delta < 0 ? to === 0 : to === panels.length - 1
    const label = (delta < 0) !== atEnd ? t`Move ${name} left` : t`Move ${name} right`
    requestAnimationFrame(() => {
      rowRef.current?.querySelector<HTMLElement>(`.compare-moves [aria-label="${CSS.escape(label)}"]`)?.focus()
    })
  }

  function commitDrag() {
    if (dragFromIndex !== null && hoverIndex !== null && dragFromIndex !== hoverIndex) {
      const next = panels.map((p) => p.mappingId)
      const [moved] = next.splice(dragFromIndex, 1)
      next.splice(hoverIndex, 0, moved)
      setOrder(next)
      setRanked(true)
    }
    setDragFromIndex(null)
    setHoverIndex(null)
  }

  const save = () => {
    reorder.mutate(
      { seriesId, orderedMappingIds: panels.map((p) => p.mappingId) },
      {
        onSuccess: () => {
          setSaved(true)
          setBlind(false)
          notifications.show({ message: now`Source priority updated`, color: 'var(--ok)' })
        },
      },
    )
  }

  // "Default for new series" means the compared sources lead the global order; sources that weren't
  // part of this comparison keep their existing relative places behind them. The disabled list is
  // passed through untouched — that switch is nothing to do with ranking.
  const applyGlobally = () => {
    if (!globalPriority) return
    const compared = panels.map((p) => p.sourceName)
    saveGlobal.mutate(
      {
        order: [...compared, ...globalPriority.order.filter((n) => !compared.includes(n))],
        disabled: globalPriority.disabled,
      },
      {
        onSuccess: () =>
          notifications.show({ message: now`Default source order updated`, color: 'var(--ok)' }),
      },
    )
  }


  // Sources that actually have an image at a given page index. Left/right walks this, not the raw
  // panel list — stepping onto a failed source would blank the screen mid-comparison.
  const panelsWithPage = (pageIndex: number) =>
    panels.map((p, index) => ({ p, index })).filter(({ p }) => p.pages[pageIndex] != null)

  const zoomStep = (axis: 'source' | 'page', delta: number) => {
    setZoom((current) => {
      if (!current) return current
      if (axis === 'page') {
        const pages = panels[current.panel]?.pages ?? []
        // Step over rows this source has no page for rather than stopping dead on one.
        for (let page = current.page + delta; page >= 0 && page < pages.length; page += delta) {
          if (pages[page] != null) {
            return { ...current, page }
          }
        }
        return current
      }

      const row = panelsWithPage(current.page)
      const at = row.findIndex(({ index }) => index === current.panel)
      const next = row[at + delta]
      return next ? { ...current, panel: next.index } : current
    })
  }

  // Arrow keys are the whole point: flicking left/right between sources on the *same* page is how
  // you actually see the difference between two scans. Comparing them by scrolling two columns
  // side by side never lines the pages up.
  useEffect(() => {
    if (!zoom) return
    const onKey = (e: KeyboardEvent) => {
      const axis = e.key === 'ArrowLeft' || e.key === 'ArrowRight' ? 'source' : 'page'
      const delta =
        e.key === 'ArrowLeft' || e.key === 'ArrowUp'
          ? -1
          : e.key === 'ArrowRight' || e.key === 'ArrowDown'
            ? 1
            : 0
      if (delta === 0) return
      e.preventDefault()
      zoomStep(axis, delta)
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
    // zoomStep closes over `panels`, which changes identity on every poll; keying the listener on
    // whether the overlay is open (not on the position) keeps it from being rebound constantly.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [zoom !== null, panels])

  const zoomPanel = zoom ? panels[zoom.panel] : undefined
  const zoomPage = zoom ? zoomPanel?.pages[zoom.page] : undefined
  const zoomRow = zoom ? panelsWithPage(zoom.page) : []
  const zoomRank = zoomRow.findIndex(({ index }) => index === zoom?.panel)
  const zoomRowNumber = (zoom?.page ?? 0) + 1
  const zoomTotalPages = zoomPanel?.pages.length ?? 0
  const zoomName = zoomPanel ? (blind ? (blindLabels.get(zoomPanel.mappingId) ?? '?') : zoomPanel.displayName) : ''
  const zoomHasPage = (delta: -1 | 1) => {
    const pages = zoomPanel?.pages ?? []
    for (let page = (zoom?.page ?? 0) + delta; page >= 0 && page < pages.length; page += delta) {
      if (pages[page] != null) return true
    }
    return false
  }

  // The point of ranking sources is the files you end up with, and those were downloaded before
  // the ranking existed. Anything on disk from a source other than the new favourite is a candidate
  // to fetch again; files imported from disk carry no source name and are never touched.
  const chapterNumber = snapshot?.chapterNumber
  const winner = panels[0]
  const winnerDisplayName = winner?.displayName
  const staleChapters = (chapters ?? []).filter(
    (c) =>
      c.hasFile &&
      c.fileSourceName !== null &&
      c.fileSourceName !== winner?.sourceName &&
      // "import" and "torrent:{indexer}" also live in this field and are not ours to replace, so
      // count only files that came from a source the comparison could actually have ranked.
      (allSources ?? []).some((x) => x.name === c.fileSourceName),
  ).length

  const runRedownload = () => {
    if (!winner) return
    const { displayName } = winner
    redownload.mutate(
      { seriesId, sourceName: winner.sourceName },
      {
        onSuccess: (result) => {
          const message =
            result.queued === 0
              ? now`Nothing queued: ${displayName} doesn't list those chapters.`
              : result.unavailable > 0
                ? now`${plural(result.queued, {
                    one: 'Queued # chapter.',
                    other: 'Queued # chapters.',
                  })} ${plural(result.unavailable, {
                    one: `# isn't on ${displayName}, so it was left as it is.`,
                    other: `# aren't on ${displayName}, so they were left as they are.`,
                  })}`
                : plural(result.queued, {
                    one: `Queued # chapter from ${displayName}.`,
                    other: `Queued # chapters from ${displayName}.`,
                  })
          notifications.show({
            color: result.queued > 0 ? 'var(--ok)' : undefined,
            message,
          })
        },
      },
    )
  }

  const pickPanel = (panel: ComparePanel) => {
    if (!pick) return
    const label = pick.label
    downloadFrom.mutate(
      { chapterId: pick.id, sourceMappingId: panel.mappingId },
      {
        onSuccess: () => {
          notifications.show({ color: 'var(--ok)', message: now`Fetching ${label} again. The file is replaced when it lands.` })
          onClose()
        },
      },
    )
  }

  const chapterOptions = (snapshot?.commonChapters ?? []).map((n) => ({
    value: String(n),
    label: t`Chapter ${n}`,
  }))

  return (
    <>
      <Modal
        opened={opened}
        onClose={onClose}
        size="min(1180px, calc(100vw - 3rem))"
        title={
          <ModalHeading
            title={pick ? t`Find a better copy of ${pickLabel}` : t`Compare sources`}
            description={
              pick ? (
                <Trans>Pick the one that looks best and Maki downloads it again from there.</Trans>
              ) : (
                <Trans>Drag your favourite first and save to set this series' download order.</Trans>
              )
            }
          />
        }
        // Full height with the column row taking what's left, so the row scrolls inside the modal
        // and its horizontal scrollbar stays on screen. Otherwise the modal itself scrolls and a
        // webtoon's tall pages push that scrollbar far below the fold.
        styles={{
          content: { height: 'calc(100dvh - var(--modal-y-offset) * 2)' },
          body: { paddingTop: 0, flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' },
        }}
        // Both modals hear the same Escape, so without this one keypress closes the zoom *and*
        // throws away the comparison behind it.
        closeOnEscape={zoom === null}
      >
        <Stack gap="md" pt="md" style={{ flex: 1, minHeight: 0 }}>

          {currentQualityLine && currentQuality && (
            <Tooltip
              label={breakdown(
                currentQuality.currentScore ?? 0,
                currentQuality.currentResolutionPoints ?? 0,
                currentQuality.currentCompressionPoints ?? 0,
                currentQuality.currentBitsPerPixel,
                currentQuality.currentUpscaledFromWidth,
              )}
              disabled={currentQuality.currentScore == null}
              withArrow
              multiline
              w={260}
            >
              <Text size="xs" c="var(--ink-3)" fw={500}>
                {currentQualityLine}
              </Text>
            </Tooltip>
          )}

          <Group justify="space-between" wrap="wrap" gap="sm">
            <Group gap="sm">
              {!pick && chapterOptions.length > 0 && (
                <Select
                  size="xs"
                  w={160}
                  label={t`Sample chapter`}
                  data={chapterOptions}
                  value={snapshot?.chapterNumber != null ? String(snapshot.chapterNumber) : null}
                  onChange={(v) => {
                    if (v) {
                      setOrder([])
                      start.mutate({ seriesId, chapterNumber: Number(v) })
                    }
                  }}
                />
              )}
            </Group>
            <Group gap="md">
              {snapshot?.pagesAligned && (
                <Tooltip
                  label={t`Pages are matched by image content, so each row is the same drawing in every column.`}
                  withArrow
                  multiline
                  w={300}
                >
                  <Badge size="sm" variant="light" color="var(--ok)" leftSection={<IconPhotoCheck size={12} />}>
                    <Trans>Pages matched</Trans>
                  </Badge>
                </Tooltip>
              )}
              <Switch
                size="xs"
                checked={blind}
                label={t`Hide source names`}
                onChange={(e) => setBlind(e.currentTarget.checked)}
              />
            </Group>
          </Group>

          {snapshot?.mixedChapters && (
            <ModalNote>
              <Trans>
                Not every source carries chapter {chapterNumber}, so some columns are
                showing their own first chapter instead. Each column says which one it got.
              </Trans>
            </ModalNote>
          )}

          {!pick && saved && ((staleChapters > 0 && winner) || isAdmin) && (
            <Callout
              tone="ok"
              actions={
                <>
                  {staleChapters > 0 && winner && (
                    <Tooltip
                      label={`${plural(staleChapters, {
                        one: '# downloaded chapter came from another source.',
                        other: '# downloaded chapters came from another source.',
                      })} ${t`Chapters ${winnerDisplayName} doesn't carry are left alone, as are files imported from disk.`}`}
                      withArrow
                      multiline
                      w={280}
                    >
                      <Button
                        size="xs"
                        variant="light"
                        leftSection={<IconRefresh size={16} />}
                        loading={redownload.isPending}
                        onClick={runRedownload}
                      >
                        <Trans>
                          Re-download {staleChapters} from {winnerDisplayName}
                        </Trans>
                      </Button>
                    </Tooltip>
                  )}
                  {isAdmin && (
                    <Tooltip
                      label={t`Puts these sources, in this order, at the front of the global priority list used when new series auto-match.`}
                      withArrow
                      multiline
                      w={260}
                    >
                      <Button
                        size="xs"
                        variant="default"
                        loading={saveGlobal.isPending}
                        onClick={applyGlobally}
                      >
                        <Trans>Also make this my default order</Trans>
                      </Button>
                    </Tooltip>
                  )}
                </>
              }
            >
              <Trans>Order saved.</Trans>
            </Callout>
          )}

          <ScrollArea type="auto" offsetScrollbars style={{ flex: 1, minHeight: 0 }}>
            <Group
              gap={0}
              align="stretch"
              wrap="nowrap"
              ref={rowRef}
              onDragOver={handleRowDragOver}
              style={{ minHeight: 200 }}
            >
              {panels.map((panel, i) => {
                const { chapterLabel, quality } = panel
                const score = quality?.score ?? null
                const weight = formatBytes(weightOf(panel))
                const name = blind ? (blindLabels.get(panel.mappingId) ?? '?') : panel.displayName
                let shift = 0
                if (dragFromIndex !== null && hoverIndex !== null && i !== dragFromIndex) {
                  if (dragFromIndex < hoverIndex && i > dragFromIndex && i <= hoverIndex) shift = -1
                  else if (dragFromIndex > hoverIndex && i >= hoverIndex && i < dragFromIndex) shift = 1
                }
                return (
                  <Box
                    key={panel.mappingId}
                    w={COLUMN_WIDTH}
                    px={6}
                    style={{
                      flex: `0 0 ${COLUMN_WIDTH}px`,
                      transform: shift ? `translateX(${shift * COLUMN_WIDTH}px)` : undefined,
                      transition: 'transform var(--dur-base) var(--ease)',
                      opacity: dragFromIndex === i ? 0 : 1,
                      pointerEvents:
                        dragFromIndex !== null && i !== dragFromIndex ? 'none' : undefined,
                    }}
                  >
                    <div
                      className="compare-panel"
                      data-leading={i === 0 && panel.status !== 'failed' ? '' : undefined}
                      draggable={!pick}
                      onDragStart={(e) => {
                        if (pick) return
                        // setDragImage on the live node keeps tracking it, so the ghost goes
                        // invisible along with the column once opacity flips to 0. A detached
                        // clone is an independent snapshot.
                        const original = e.currentTarget
                        const clone = original.cloneNode(true) as HTMLElement
                        clone.style.position = 'fixed'
                        clone.style.top = '-9999px'
                        clone.style.left = '-9999px'
                        clone.style.width = `${original.offsetWidth}px`
                        clone.style.pointerEvents = 'none'
                        document.body.appendChild(clone)
                        e.dataTransfer.setDragImage(clone, e.nativeEvent.offsetX, 20)
                        setTimeout(() => document.body.removeChild(clone), 0)
                        setDragFromIndex(i)
                        setHoverIndex(i)
                      }}
                      onDragEnd={pick ? undefined : commitDrag}
                      style={{ cursor: pick ? undefined : 'grab' }}
                    >
                      <Group gap={6} wrap="nowrap" mb="xs">
                        {!pick && <IconGripVertical size={16} style={{ opacity: 0.5 }} />}
                        <span className="compare-rank tnum">{i + 1}</span>
                        <Text size="sm" fw={500} truncate>
                          {name}
                        </Text>
                        {pick && pick.currentSourceName === panel.sourceName && (
                          <Badge size="sm" variant="light" color="var(--neutral)">
                            <Trans>Current copy</Trans>
                          </Badge>
                        )}
                        {snapshot?.mixedChapters && panel.chapterLabel && (
                          <Badge size="sm" variant="light" color="var(--neutral)">
                            <Trans>Ch. {chapterLabel}</Trans>
                          </Badge>
                        )}
                        {snapshot?.pagesAligned && panel.status === 'ready' && !panel.aligned && (
                          <Tooltip
                            label={t`This source's images don't match the others, usually a different edition or scanlation. Its pages are shown as served, so the rows don't line up with the other columns.`}
                            withArrow
                            multiline
                            w={280}
                          >
                            <Badge size="sm" variant="light" color="var(--warn)">
                              <Trans>Unmatched</Trans>
                            </Badge>
                          </Tooltip>
                        )}
                        {!pick && (
                          <span className="compare-moves">
                            <ActionIcon
                              variant="subtle"
                              color="var(--neutral)"
                              size="sm"
                              aria-label={t`Move ${name} left`}
                              disabled={i === 0}
                              draggable={false}
                              onClick={() => moveColumn(i, -1, name)}
                            >
                              <IconChevronLeft size={16} />
                            </ActionIcon>
                            <ActionIcon
                              variant="subtle"
                              color="var(--neutral)"
                              size="sm"
                              aria-label={t`Move ${name} right`}
                              disabled={i === panels.length - 1}
                              draggable={false}
                              onClick={() => moveColumn(i, 1, name)}
                            >
                              <IconChevronRight size={16} />
                            </ActionIcon>
                          </span>
                        )}
                      </Group>

                      {quality && (
                        <Group gap={6} wrap="wrap" mb={4}>
                          <Badge size="sm" variant="light" color={QUALITY_TIER_COLOR[quality.tier]}>
                            {tierWidthLabel(renderLabel, quality.tier, quality.medianWidth)}
                          </Badge>
                          {quality.upscaledFromWidth != null && (
                            <Tooltip label={upscaledNote(quality.upscaledFromWidth)} withArrow multiline w={260}>
                              <Badge size="sm" variant="light" color="var(--warn)">
                                <Trans>Upscaled</Trans>
                              </Badge>
                            </Tooltip>
                          )}
                          <Tooltip label={scoreBreakdown(quality)} withArrow multiline w={260}>
                            <Text size="xs" c="var(--ink-3)">
                              <Trans>Score {score}</Trans>
                            </Text>
                          </Tooltip>
                          {pick &&
                            (quality.isUpgrade ? (
                              <Badge size="sm" variant="light" color="var(--ok)">
                                <Trans>Upgrade</Trans>
                              </Badge>
                            ) : (
                              quality.reason && (
                                <Text size="xs" c="var(--ink-3)">
                                  {upgradeReasonLabel(renderLabel, quality.reason)}
                                </Text>
                              )
                            ))}
                        </Group>
                      )}
                      {quality && quality.matchedFormats.length > 0 && (
                        <Text size="xs" c="var(--ink-3)" mb={4} truncate>
                          {quality.matchedFormats.join(', ')}
                        </Text>
                      )}

                      {panel.status === 'ready' && panel.pages.some((x) => x !== null) && (
                        <Tooltip
                          label={t`Total bytes across the pages shown. Bigger is not always better.`}
                          withArrow
                          multiline
                          w={280}
                        >
                          <Text size="xs" c="var(--ink-3)" mb={6}>
                            <Trans>{weight} total</Trans>
                          </Text>
                        </Tooltip>
                      )}

                      {pick && panel.status === 'ready' && (
                        <Stack gap={6} mb="xs">
                          {panel.pageCount !== null && (
                            <Text size="xs" c="var(--ink-3)">
                              {plural(panel.pageCount, { one: '# page', other: '# pages' })}
                            </Text>
                          )}
                          <Tooltip
                            label={t`The current file moves to trash rather than being deleted outright, so this can be undone from Activity if the new copy turns out worse.`}
                            withArrow
                            multiline
                            w={260}
                          >
                            <Button
                              size="xs"
                              variant={i === 0 ? 'filled' : 'default'}
                              fullWidth
                              loading={
                                downloadFrom.isPending &&
                                downloadFrom.variables?.sourceMappingId === panel.mappingId
                              }
                              onClick={() => pickPanel(panel)}
                            >
                              <Trans>Use this copy</Trans>
                            </Button>
                          </Tooltip>
                        </Stack>
                      )}

                      {panel.status === 'failed' ? (
                        <Note tone="danger">
                          {panel.error ?? <Trans>Couldn't load this source's pages.</Trans>}
                        </Note>
                      ) : panel.status === 'ready' ? (
                        <Stack gap="xs">
                          {panel.pages.map((page, pageIndex) => {
                            const rowNumber = pageIndex + 1
                            return page ? (
                              <Box key={page.url}>
                                <UnstyledButton
                                  className="compare-page"
                                  aria-label={t`Open row ${rowNumber} from ${name} at full size`}
                                  draggable={false}
                                  onMouseDown={(e) => e.stopPropagation()}
                                  onClick={() => setZoom({ panel: i, page: pageIndex })}
                                >
                                  <Image src={page.url} alt="" fit="contain" draggable={false} />
                                </UnstyledButton>
                                <Text fz="var(--type-micro)" c="var(--ink-3)" ta="center" mt={2}>
                                  <MetaList
                                    inline
                                    items={[page.width ? `${page.width}×${page.height}` : null, formatBytes(page.bytes)]}
                                  />
                                </Text>
                              </Box>
                            ) : (
                              <Box
                                // A gap's identity really is its row: there is no page to key on.
                                key={`gap-${pageIndex}`}
                                h={120}
                                style={{
                                  display: 'flex',
                                  alignItems: 'center',
                                  justifyContent: 'center',
                                  border: '1px dashed var(--ink-3)',
                                  borderRadius: 'var(--mantine-radius-xs)',
                                  opacity: 0.4,
                                }}
                              >
                                <Text size="xs" c="var(--ink-3)">
                                  <Trans>No matching page</Trans>
                                </Text>
                              </Box>
                            )
                          })}
                        </Stack>
                      ) : (
                        <Stack gap="xs">
                          <Skeleton height={320} radius="sm" />
                          <Text size="xs" c="var(--ink-3)" ta="center">
                            {panel.status === 'listing' ? (
                              <Trans>Looking up chapters…</Trans>
                            ) : (
                              <Trans>Fetching pages…</Trans>
                            )}
                          </Text>
                        </Stack>
                      )}
                    </div>
                  </Box>
                )
              })}
            </Group>
          </ScrollArea>

          <ModalFooter status={!pick && <Trans>Maki downloads from the first column first.</Trans>}>
            <Button variant="default" onClick={onClose}>
              <Trans>Close</Trans>
            </Button>
            {!pick && (
              <Button loading={reorder.isPending} disabled={panels.length === 0} onClick={save}>
                <Trans>Save order</Trans>
              </Button>
            )}
          </ModalFooter>
        </Stack>
      </Modal>

      {/* Fit-to-column is fine for layout but useless for judging a scan, so a click gives the
          image at its own resolution — and then left/right swaps that same page between sources. */}
      <Modal
        opened={zoom !== null}
        onClose={() => setZoom(null)}
        size="auto"
        withCloseButton={false}
        padding={0}
        attributes={{ content: { 'aria-label': t`Page at full size` } }}
        styles={{ content: { overflow: 'hidden' } }}
      >
        {zoomPage && zoomPanel && (
          <Stack gap={0}>
            {/* The controls wrap on a narrow screen; Close keeps its own slot at the top right. */}
            <Group justify="space-between" align="flex-start" wrap="nowrap" px="sm" py={6} gap="xs">
              <Group gap="md" wrap="wrap" style={{ flex: 1, minWidth: 0, rowGap: 4 }}>
                <Group gap="xs" wrap="nowrap">
                  <ActionIcon
                    variant="subtle"
                    size="sm"
                    data-disabled={zoomRank <= 0 || undefined}
                    aria-disabled={zoomRank <= 0 || undefined}
                    onClick={() => zoomStep('source', -1)}
                    aria-label={t`Previous source`}
                  >
                    <IconChevronLeft size={16} />
                  </ActionIcon>
                  <Text size="sm" fw={500} miw={110} ta="center">
                    {zoomName}
                  </Text>
                  <ActionIcon
                    variant="subtle"
                    size="sm"
                    data-disabled={zoomRank < 0 || zoomRank >= zoomRow.length - 1 || undefined}
                    aria-disabled={zoomRank < 0 || zoomRank >= zoomRow.length - 1 || undefined}
                    onClick={() => zoomStep('source', 1)}
                    aria-label={t`Next source`}
                  >
                    <IconChevronRight size={16} />
                  </ActionIcon>
                </Group>
                <Group gap={4} wrap="nowrap">
                  <ActionIcon
                    variant="subtle"
                    size="sm"
                    data-disabled={!zoomHasPage(-1) || undefined}
                    aria-disabled={!zoomHasPage(-1) || undefined}
                    onClick={() => zoomStep('page', -1)}
                    aria-label={t`Previous page`}
                  >
                    <IconChevronUp size={16} />
                  </ActionIcon>
                  <ActionIcon
                    variant="subtle"
                    size="sm"
                    data-disabled={!zoomHasPage(1) || undefined}
                    aria-disabled={!zoomHasPage(1) || undefined}
                    onClick={() => zoomStep('page', 1)}
                    aria-label={t`Next page`}
                  >
                    <IconChevronDown size={16} />
                  </ActionIcon>
                </Group>
                <Text size="xs" c="var(--ink-3)">
                  <MetaList
                    inline
                    items={[
                      <Trans key="row">
                        Row {zoomRowNumber} of {zoomTotalPages}
                      </Trans>,
                      zoomPage.width ? `${zoomPage.width}×${zoomPage.height}` : null,
                      formatBytes(zoomPage.bytes),
                    ]}
                  />
                </Text>
              </Group>
              <ActionIcon
                variant="subtle"
                size="sm"
                style={{ flex: 'none' }}
                onClick={() => setZoom(null)}
                aria-label={t`Close`}
              >
                <IconX size={16} />
              </ActionIcon>
            </Group>

            <VisuallyHidden aria-live="polite" aria-atomic>
              <Trans>
                {zoomName}, row {zoomRowNumber} of {zoomTotalPages}
              </Trans>
            </VisuallyHidden>
            <Box style={{ maxHeight: '80vh', overflow: 'auto' }}>
              <img
                src={zoomPage.url}
                alt=""
                style={{ maxWidth: '90vw', display: 'block' }}
              />
            </Box>

            <Text size="xs" c="var(--ink-3)" ta="center" px="sm" py={6}>
              <MetaList
                inline
                items={[
                  <Trans key="swap">← → swap source</Trans>,
                  <Trans key="page">↑ ↓ change page</Trans>,
                  <Trans key="esc">Esc closes</Trans>,
                ]}
              />
            </Text>
          </Stack>
        )}
      </Modal>
    </>
  )
}
