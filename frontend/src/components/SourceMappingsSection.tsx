import { errorText } from '../api/errorText'
import { memo, Fragment, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type DragEvent } from 'react'
import {
  ActionIcon,
  Box,
  Button,
  Group,
  Image,
  Loader,
  MultiSelect,
  Popover,
  Select,
  Skeleton,
  Stack,
  Switch,
  Table,
  Text,
  VisuallyHidden,
} from '@mantine/core'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../lib/motion'
import { HoverTooltip } from './series/HoverTooltip'
import {
  IconAlertTriangle,
  IconArrowDown,
  IconArrowUp,
  IconChevronDown,
  IconChevronUp,
  IconColumns,
  IconDotsVertical,
  IconFileZip,
  IconGripVertical,
  IconRuler,
  IconSortAscendingNumbers,
  IconExternalLink,
  IconLink,
  IconLinkOff,
  IconPencil,
  IconPlugConnected,
  IconPower,
  IconRefresh,
  IconTrash,
  IconWand,
} from '../lib/icons'
import { useDebouncedValue, useTimeout } from '@mantine/hooks'
import { useQueryClient } from '@tanstack/react-query'
import { forget, markOf, willLeave } from '../lib/reflow'
import { notifications } from '../lib/toast'
import {
  useAutoMatchSources,
  useCreateMapping,
  useDeleteMapping,
  useDismissNearMiss,
  useRefreshSourceSnapshots,
  useRemoveMapping,
  useSourceMappingRemoval,
  useResolveSourceUrl,
  useSourceMappings,
  useSourceMatchFailures,
  useSourceMatchProgress,
  useSourceNearMisses,
  useSources,
  useSourceSearch,
  useReorderMappings,
  useUpdateMapping,
  type SourceOrderMode,
} from '../api/hooks'
import { FoldCheckProgress, MeasureProgress, MeasureResult, ScoutCell } from './SourceMeasurePanel'
import type { LocalizedTitle, SourceMappingDto } from '../api/types'
import { useDirectReleases, volumesText } from '../api/directReleases'
import { englishSearchTitles } from '../api/titles'
import {
  QUALITY_TIER_COLOR,
  QUALITY_TIER_LABELS,
  useMeasureSources,
  useSetSourceOrderMode,
  useSourceOrder,
  type QualityTierName,
  type SourceQualityDto,
} from '../api/upgrades'
import { offersPermanentDelete } from '../api/recycleBin'
import { useAuth } from '../auth/AuthProvider'
import { LazyWindow } from './LazyOverlay'
import { usePhoneWidth } from '../lib/phoneWidth'
import { formatDateTime, formatDecimal, formatRecentDate } from '../format'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { EmptyState } from './ui/EmptyState'
import { ListError } from './ui/ListState'
import { Menu } from './ui/Menu'
import { MetaList } from './ui/MetaList'
import { Modal } from './ui/Modal'
import { ConfirmDialog, type ConfirmItem } from './ui/ConfirmDialog'
import { BinNote } from './BinNote'
import { PermanentDeleteFallback } from './PermanentDeleteFallback'
import { ModalFooter, ModalHeading, ModalNote } from './ui/ModalShell'
import { Note } from './ui/Note'
import { OverflowButton } from './ui/OverflowButton'
import { Panel } from './ui/Panel'
import { Reflow } from './ui/Reflow'
import { SearchInput } from './ui/SearchInput'
import { StatusDot } from './ui/StatusDot'
import { SeriesLine } from './ui/SeriesLine'
import { useLingui as useLinguiReact } from '@lingui/react'
import { msg, t as now, plural } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useLabel } from '../i18n-context'
import { SOURCE_ICONS, SourceIcon, sourceHost } from '../sourceIcons'
import { invalidateKeys } from '../api/apiHelpers'
import { ApiError } from '../api/client'
import type { WizardRequest } from '../pages/settings/ManageSourcesModal'
import { retryableLazy } from '../lib/retryableLazy'
import { ensureCatalogGroup } from '../i18n'

const LazySourceCompareModal = retryableLazy(() =>
  import('./SourceCompareModal').then((m) => ({ default: m.SourceCompareModal })),
)

const LazyManageSourcesModal = retryableLazy(() =>
  Promise.all([import('../pages/settings/ManageSourcesModal'), ensureCatalogGroup('settings')]).then(([m]) => ({
    default: m.ManageSourcesModal,
  })),
)
import { useSourceLabel } from '../sourceLabels'
import { SourceReleases } from './SourceReleases'
import { MonoValue } from './ui/MonoValue'
import { PanelTitle } from './ui/PanelTitle'
import { MODAL_SIZE } from './ui/modalSizes'
import { Callout } from './ui/Callout'
import { DrillChoices } from './ui/DrillPanel'
import { LightBadge } from './series/lightMantine'
import { useRowFold } from './series/useRowFold'
import type { NumberingClashPair } from '../lib/numberingClash'
import { formatList } from '../lib/listFormat'
import { announce } from '../lib/announce'
import { useReorderFocus } from '../lib/reorder'

const ORIGIN_LABELS: Record<string, MessageDescriptor> = {
  TitleSearch: msg`Title search`,
  CrossId: msg`Cross-id`,
  Manual: msg`Manual`,
}

const HEADER_TIP_EVENTS = { hover: true, focus: true, touch: true }

const menuHint = { display: 'block', mt: 2, size: 'xs', fw: 400, lh: 1.4, c: 'var(--ink-3)' } as const

const ORIGIN_COLORS: Record<string, string> = {
  TitleSearch: 'var(--info)',
  CrossId: 'var(--ok)',
  Manual: 'var(--ok)',
  Unknown: 'var(--neutral)'
}

export const SourceMappingsSection = memo(function SourceMappingsSection({
  seriesId,
  seriesTitle,
  altTitles = [],
  matching = false,
  numberingClashes = [],
}: {
  seriesId: number
  seriesTitle: string
  /** Offered as one-click searches in the link modal, since a source may list the work under one. */
  altTitles?: LocalizedTitle[]
  /**
   * Auto-matching is still running in the background (a series added seconds ago). Without it a
   * fresh series reads "No sources linked. Chapters cannot be synced or downloaded." for the half
   * minute the source searches take, which is alarming and wrong.
   */
  matching?: boolean
  /** Pairs from `Series.numberingClash`, so each row involved can say which side of a clash it is on. */
  numberingClashes?: NumberingClashPair[]
}) {
  const { data: mappings, isFetching: mappingsFetching } = useSourceMappings(seriesId)
  const { data: sourceOrder } = useSourceOrder(seriesId)
  const setOrderMode = useSetSourceOrderMode(seriesId)
  const measureSources = useMeasureSources(seriesId)
  const scout = sourceOrder?.scout
  const scouting = scout?.running ?? false
  const foldCheck = sourceOrder?.foldCheck ?? null
  const folding = foldCheck?.running ?? false
  const scoutPlanned = scout?.probes ?? 0
  const scoutMeasured = scout?.measured ?? 0
  const reorderMappings = useReorderMappings()
  const seenKey = `maki:scout-seen:${seriesId}`
  const [seenScout, setSeenScout] = useState<string | null>(() => {
    try {
      return localStorage.getItem(seenKey)
    } catch {
      return null
    }
  })
  const dismissScout = () => {
    const finished = scout?.finishedAtUtc ?? null
    setSeenScout(finished)
    try {
      if (finished) localStorage.setItem(seenKey, finished)
    } catch {
      // Private mode or blocked storage: the card just comes back on the next visit.
    }
  }
  const showScoutResult = !!scout && !scout.running && !!scout.finishedAtUtc && seenScout !== scout.finishedAtUtc
  const scoutProgressFor = (mappingId: number) =>
    scouting || showScoutResult ? scout?.sources.find((s) => s.mappingId === mappingId) : undefined
  const qualities = sourceOrder?.sources
  const byQuality = sourceOrder?.mode === 'quality'
  // Manual order sorts switched-off sources in with the rest, so turning one back on returns it to its old place.
  const orderedMappings = useMemo(() => {
    if (!mappings) return mappings
    if (!byQuality) return [...mappings].sort((a, b) => a.priority - b.priority || a.id - b.id)
    const rank = new Map(sourceOrder.order.map((id, i) => [id, i]))
    return [...mappings].sort((a, b) => (rank.get(a.id) ?? Infinity) - (rank.get(b.id) ?? Infinity))
  }, [mappings, byQuality, sourceOrder])
  const reorder = useRowReorder(seriesId, orderedMappings)
  const { data: sources } = useSources()
  const { data: progress } = useSourceMatchProgress(seriesId)
  const { data: failedSources } = useSourceMatchFailures(seriesId)
  const { data: nearMisses } = useSourceNearMisses(seriesId)
  const dismissNearMiss = useDismissNearMiss(seriesId)
  const queryClient = useQueryClient()
  const updateMapping = useUpdateMapping()
  const deleteMapping = useDeleteMapping()
  const removeMapping = useRemoveMapping()
  const createMapping = useCreateMapping()
  const autoMatch = useAutoMatchSources()
  const refreshSnapshots = useRefreshSourceSnapshots()
  const { can } = useAuth()
  const { data: directReleases } = useDirectReleases(seriesId, can('DownloadChapters'))

  const { t, i18n } = useLingui()
  const renderLabel = useLabel()
  const sourceLabel = useSourceLabel()
  const failedNames = failedSources.map(sourceLabel).join(', ')
  const clashTip = (names: string) => t`Numbering clashes with ${names}`
  const [modalOpen, setModalOpen] = useState(false)
  const [compareOpen, setCompareOpen] = useState(false)
  const [orderOpen, setOrderOpen] = useState(false)
  const hintId = useId()
  const phone = usePhoneWidth()
  const [sourceName, setSourceName] = useState<string | null>(null)
  const [query, setQuery] = useState(seriesTitle)
  const otherEnglishTitles = useMemo(() => englishSearchTitles(altTitles, seriesTitle), [altTitles, seriesTitle])
  const [removing, setRemoving] = useState<SourceMappingDto | null>(null)
  const [expanded, setExpanded] = useState<Record<number, boolean>>({})
  const removingSourceName = removing ? sourceLabel(removing.sourceName) : undefined
  const [deleteFiles, setDeleteFiles] = useState(false)
  const [binRefused, setBinRefused] = useState(false)
  const [fallbackOpen, setFallbackOpen] = useState(false)
  const [debounced] = useDebouncedValue(query, 400)
  // A pasted URL bypasses search: the backend maps it to a source + series id.
  const pastedUrl = /^https?:\/\//i.test(debounced.trim()) ? debounced.trim() : ''
  const {
    data: results,
    isFetching,
    error: searchError,
    refetch: searchAgain,
  } = useSourceSearch(
    sourceName ?? '',
    pastedUrl ? '' : debounced,
  )
  const {
    data: resolved,
    isFetching: resolving,
    error: resolveError,
  } = useResolveSourceUrl(pastedUrl)
  // No source knows the pasted address: an admin can set the site up as a custom source right here,
  // or fix the one that already reads that host but whose series template didn't match.
  const [setupSite, setSetupSite] = useState<WizardRequest | null>(null)
  const searching = (isFetching && !results?.length) || (resolving && !resolved)
  const unrecognised = resolveError instanceof ApiError && resolveError.code === 'error.search.noSourceRecognizesUrl'
  const pastedHost = pastedUrl ? sourceHost(pastedUrl) : null
  const ownerOfHost = pastedHost
    ? sources?.find((s) => s.custom && sourceHost(s.baseUrl) === pastedHost) ?? null
    : null

  // A source switched off in Settings can't be linked, and its existing mappings here are
  // inert: their own on/off state is kept and shown read-only rather than being rewritten.
  const unmappedSources = sources?.filter(
    (s) => s.enabled && !mappings?.some((m) => m.sourceName === s.name),
  )
  const sourceDisabled = (name: string) =>
    sources?.some((s) => s.name === name && !s.enabled) ?? false
  const nothingLeftToMatch = !unmappedSources || unmappedSources.length === 0
  const suggestions = (nearMisses ?? []).filter((n) =>
    unmappedSources?.some((s) => s.name === n.sourceName),
  )

  // Sources whose "No match" has been up long enough to read. Kept here rather than derived, because
  // nothing else knows that this table has shown it.
  const [faded, setFaded] = useState<Record<string, true>>({})
  const hasProgress = Object.keys(progress ?? {}).length > 0
  // Cleared off the back of the progress map emptying, which `sourceMatchFinished` does. Hanging it
  // off `matching` instead would race the pushes: a run's `Searching` lines land before the client
  // has noticed the series went back to matching.
  useEffect(() => {
    if (!hasProgress) setFaded({})
  }, [hasProgress])
  // Polling fallback: if `matching` transitioned true -> false without a `sourceMatchFinished`
  // push (e.g. a dropped hub connection), clear stale progress once mappings finish refetching.
  // Never clear when `matching` was already false: a new run's `Searching` pushes arrive before
  // the series query notices `sourceMatchPending` flipped back to true.
  const sawMatchingRef = useRef(matching)
  if (matching) sawMatchingRef.current = true
  useEffect(() => {
    if (sawMatchingRef.current && !matching && !mappingsFetching && hasProgress) {
      sawMatchingRef.current = false
      queryClient.setQueryData(['sourcematch-progress', seriesId], {})
    }
  }, [matching, mappingsFetching, hasProgress, queryClient, seriesId])

  // Refresh the series row and chapters once the background split-chapter merge finishes so
  // resolved clashes and folded chapters appear without a reload.
  const wasFoldingRef = useRef(folding)
  useEffect(() => {
    if (wasFoldingRef.current && !folding) {
      invalidateKeys(queryClient, [['series', seriesId], ['chapters', seriesId]])
    }
    wasFoldingRef.current = folding
  }, [folding, queryClient, seriesId])

  const [clashesOpen, setClashesOpen] = useState(false)

  const [statusMounted, setStatusMounted] = useState(matching)
  if (matching && !statusMounted) setStatusMounted(true)

  /**
   * The rows to draw for sources the matcher is still working through — the server announces every
   * source it is about to search before it searches any of them, in priority order, so this is that
   * list minus the ones that have since resolved. Kept visible while `progress` still holds entries
   * from a just-finished run so the table never collapses while mappings and order refetch.
   */
  const pendingRows = useMemo(() => {
    if (!matching && !hasProgress) return []
    const linked = new Set(mappings?.map((m) => m.sourceName) ?? [])
    return Object.entries(progress ?? {})
      .filter(([name]) => !linked.has(name) && !faded[name])
      .map(([name, state]) => ({ name, state }))
  }, [matching, hasProgress, mappings, progress, faded])

  // FLIP reorder + cell settle-in when pending rows swap into real mappings or rows reorder into
  // their final quality order. Uses `offsetTop` (unaffected by in-flight transforms) and skips
  // FLIP on row removal so deleting a source never bumps the remaining rows up and down.
  const tbodyRef = useRef<HTMLTableSectionElement>(null)
  const prevRowTopsRef = useRef<Map<string, number>>(new Map())
  const prevPendingRef = useRef<Set<string>>(new Set())
  useLayoutEffect(() => {
    const tbody = tbodyRef.current
    const currentPending = new Set(pendingRows.map((r) => r.name))
    const nextTops = new Map<string, number>()

    if (tbody) {
      const reducedMotion =
        document.documentElement.hasAttribute('data-reduce-motion') ||
        window.matchMedia('(prefers-reduced-motion: reduce)').matches

      // Not a removed row, which `Reflow` keeps in the table while it fades.
      const rows = Array.from(tbody.querySelectorAll<HTMLTableRowElement>('tr[data-source]:not([inert])'))
      const nextSources = rows.map((tr) => tr.dataset.source).filter((s): s is string => !!s)
      const prevTops = prevRowTopsRef.current
      const sameRowSet =
        prevTops.size === nextSources.length && nextSources.every((source) => prevTops.has(source))
      // Reflow slides the rest up behind a row that leaves on a mark.
      const reflowed = [...prevTops.keys()].some(
        (source) => !nextSources.includes(source) && markOf(`source:${source}`)?.kind === 'leave',
      )
      const shouldFlip = !reflowed && (prevPendingRef.current.size > 0 || sameRowSet)

      rows.forEach((tr) => {
        const source = tr.dataset.source
        if (!source) return
        const top = tr.offsetTop
        nextTops.set(source, top)

        if (reducedMotion) return

        const prevTop = prevTops.get(source)
        if (shouldFlip && prevTop !== undefined && Math.abs(prevTop - top) > 1 && typeof tr.animate === 'function') {
          tr.animate(
            [{ transform: `translateY(${prevTop - top}px)` }, { transform: 'translateY(0)' }],
            { duration: pacedMs(DUR.slide), easing: EASE_MOVE_CSS },
          )
        }

        if (prevPendingRef.current.has(source) && !currentPending.has(source)) {
          // Keep the source icon and name steady; gently fade in the newly resolved cells and badges.
          const settleTargets = tr.querySelectorAll<HTMLElement>(':scope > td:not([data-stack="lead"]), [data-settle]')
          settleTargets.forEach((el) => {
            if (typeof el.animate === 'function') {
              el.animate([{ opacity: 0 }, { opacity: 1 }], {
                duration: pacedMs(DUR.medium),
                easing: EASE_MOVE_CSS,
              })
            }
          })
        }
      })
    }

    prevRowTopsRef.current = nextTops
    prevPendingRef.current = currentPending
  }, [orderedMappings, pendingRows])

  const removingSource = removing?.sourceName
  useEffect(() => {
    if (!removingSource) return
    const listed = [`source:${removingSource}`, `source-details:${removingSource}`]
    if (removeMapping.isPending) willLeave(...listed)
    else if (removeMapping.isError) forget(...listed)
  }, [removingSource, removeMapping.isPending, removeMapping.isError])

  // Both switches, as everywhere else: a mapping is only live if its own toggle is on *and* the
  // source isn't switched off globally. Comparing one source against nothing proves nothing.
  const comparable =
    mappings?.filter((m) => m.enabled && !sourceDisabled(m.sourceName)).length ?? 0
  const tryOrder = new Map(
    (orderedMappings ?? [])
      .filter((m) => m.enabled && !sourceDisabled(m.sourceName))
      .map((m, i) => [m.id, i + 1]),
  )
  const missingSnapshots =
    mappings?.filter(
      (m) =>
        m.id !== removing?.id &&
        m.enabled &&
        !sourceDisabled(m.sourceName) &&
        !m.chapterSnapshotAt,
    ) ?? []
  const removal = useSourceMappingRemoval(removing ? { id: removing.id, seriesId } : null)
  const otherMappings = (mappings?.length ?? 1) - 1
  const missingSnapshotNames = missingSnapshots.map((m) => sourceLabel(m.sourceName)).join(', ')

  /** What removing `removing` does, counted by the server from the same plan the removal follows. */
  const removalItems = (): ConfirmItem[] => {
    const counted = removal.data
    // A 409 says a refresh comes first, and any failure leaves the lines without numbers.
    const count = (n: number | undefined) =>
      removal.isPending && missingSnapshots.length === 0 ? ('counting' as const) : n
    const files = counted?.detachedFiles
    const lines: ConfirmItem[] = []
    if (counted?.removedChapters === 0) {
      lines.push({ effect: 'stays', label: t`No chapter goes`, note: t`Everyone's reading progress and bookmarks stay.` })
    } else {
      lines.push({
        effect: 'goes',
        count: count(counted?.removedChapters),
        label: (n) =>
          n === undefined
            ? t`Chapters only ${removingSourceName} lists`
            : plural(n, {
                one: `# chapter only ${removingSourceName} lists`,
                other: `# chapters only ${removingSourceName} lists`,
              }),
        note: t`Everyone's reading progress, bookmarks and notes go too. This can't be undone.`,
      })
    }
    if (counted?.retainedChapters === 0) {
      lines.push({ effect: 'note', label: t`No chapter stays`, note: t`No other source lists any of them.` })
    } else {
      lines.push({
        effect: 'stays',
        count: count(counted?.retainedChapters),
        label: (n) =>
          n === undefined ? t`Other chapters stay` : plural(n, { one: '# chapter stays', other: '# chapters stay' }),
        note: t`They switch to another source where one lists them.`,
      })
    }
    const unlinked = (n: number | undefined) =>
      n === undefined ? t`Files become unlinked` : plural(n, { one: '# file becomes unlinked', other: '# files become unlinked' })
    if (files === 0) {
      lines.push({ effect: 'stays', label: t`No file changes` })
    } else if (!can('DeleteSeries')) {
      lines.push({ effect: 'stays', count: count(files), label: unlinked, note: t`They stay in the Files tab.` })
    } else {
      lines.push({
        effect: 'choice',
        icon: IconFileZip,
        count: count(files),
        label: (n) =>
          !deleteFiles
            ? unlinked(n)
            : n === undefined
              ? t`Files are deleted`
              : plural(n, { one: '# file is deleted', other: '# files are deleted' }),
        note: !deleteFiles ? t`They stay in the Files tab.` : <BinNote refused={binRefused} one={files === 1} />,
        choice: { value: deleteFiles ? 'delete' : 'keep', onChange: (value) => setDeleteFiles(value === 'delete') },
      })
    }
    lines.push({
      effect: 'note',
      icon: IconLinkOff,
      label: t`Maki won't link it again on its own`,
      note: t`Linking it by hand undoes that.`,
    })
    return lines
  }
  const removeWithCleanup = (permanent = false) =>
    removing &&
    removeMapping.mutate(
      { id: removing.id, seriesId, deleteFiles, permanent },
      {
        onSuccess: (result) => {
          const kept = result.detachedFiles - result.deletedFiles
          const failedCount = result.failedFileDeletions
          const chaptersMsg = plural(result.removedChapters, {
            one: 'Removed # unsupported chapter',
            other: 'Removed # unsupported chapters',
          })
          const filesMsg =
            kept > 0
              ? plural(kept, {
                  one: '# file left unlinked',
                  other: '# files left unlinked',
                })
              : null
          const failuresMsg =
            failedCount > 0
              ? plural(failedCount, {
                  one: '# could not be deleted',
                  other: '# could not be deleted',
                })
              : null
          notifications.show({
            message: [chaptersMsg, filesMsg, failuresMsg].filter(Boolean).join('; '),
            color: failedCount > 0 ? 'var(--warn)' : 'var(--ok)',
          })
          setRemoving(null)
        },
        onError: (error) => {
          if (offersPermanentDelete(error)) setBinRefused(true)
        },
      },
    )

  const orderValue = sourceOrder?.seriesMode ?? 'default'
  const orderOptions = [
    {
      value: 'default',
      label:
        sourceOrder?.defaultMode === 'quality' ? t`Default (best quality first)` : t`Default (manual priority)`,
      hint: mappings?.some((m) => m.sourceName === 'madokami' && m.enabled && !sourceDisabled(m.sourceName))
        ? t`Follows the order set in Settings, but Madokami's digital chapters go first unless another source measures better.`
        : t`Follows the order set in Settings.`,
    },
    { value: 'manual', label: t`Manual priority`, hint: t`Lower number = tried first when downloading` },
    {
      value: 'quality',
      label: t`Best quality first`,
      hint: t`Downloads try the best-scoring source first. Priority only breaks ties.`,
    },
  ]
  const orderLabel = orderOptions.find((o) => o.value === orderValue)?.label ?? ''
  // Auto-match, then Link source, give up their words before the menu drops to a line of its own.
  const headRow = useRef<HTMLDivElement>(null)
  const headActions = useRef<HTMLDivElement>(null)
  const fold = useRowFold(headActions, 2, `${orderLabel}|${i18n.locale}`, !phone, headRow)
  const openLink = () => {
    setSourceName(unmappedSources?.[0]?.name ?? null)
    setQuery(seriesTitle)
    setModalOpen(true)
  }
  const matchNow = () =>
    autoMatch.mutate([seriesId], {
      onSuccess: () =>
        notifications.show({
          message: now`Searching sources for a match…`,
        }),
    })

  const link = (mappingName: string, sourceSeriesId: string, url: string) => {
    if (createMapping.isPending) return
    createMapping.mutate(
      { seriesId, sourceName: mappingName, sourceSeriesId, url },
      {
        onSuccess: () => {
          const name = sourceLabel(mappingName)
          notifications.show({ message: now`Linked ${name}`, color: 'var(--ok)' })
          setModalOpen(false)
        },
      },
    )
  }

  return (
    <>
      <Group ref={headRow} justify="space-between" className="panel-title-row">
        <PanelTitle icon={IconPlugConnected}>
          <Trans>Sources</Trans>
        </PanelTitle>
        {/* Both held while auto-matching runs: (SeriesId, SourceName) is unique, so a hand-linked
            source that the matcher is about to add itself fails its whole batch of mappings. */}
        <Group ref={headActions} gap="xs">
          {sourceOrder && (
            <Popover
              opened={orderOpen}
              onChange={setOrderOpen}
              position="bottom-end"
              width={300}
              shadow="md"
              trapFocus
              returnFocus
            >
              <Popover.Target>
                <Button
                  size="xs"
                  variant="default"
                  leftSection={<IconSortAscendingNumbers size={16} />}
                  rightSection={<IconChevronDown size={16} />}
                  aria-label={t`Download order: ${orderLabel}`}
                  aria-expanded={orderOpen}
                  onClick={() => setOrderOpen((o) => !o)}
                >
                  {orderLabel}
                </Button>
              </Popover.Target>
              <Popover.Dropdown p={6}>
                <DrillChoices
                  label={t`Download order`}
                  heading={t`Download order`}
                  value={orderValue}
                  options={orderOptions}
                  onPick={(value) => {
                    setOrderOpen(false)
                    if (value !== orderValue) setOrderMode.mutate(value === 'default' ? null : (value as SourceOrderMode))
                  }}
                />
              </Popover.Dropdown>
            </Popover>
          )}
          <HoverTooltip
            label={t`Auto-matching is still running. It'll be free in a moment.`}
            disabled={!matching}
          >
            <Box component="span" display="inline-flex">
              {fold >= 2 ? (
                <ActionIcon
                  variant="light"
                  size={30}
                  aria-label={t`Link source`}
                  data-tip={matching ? undefined : t`Link source`}
                  disabled={matching || nothingLeftToMatch}
                  onClick={openLink}
                >
                  <IconLink size={16} />
                </ActionIcon>
              ) : (
                <Button
                  size="xs"
                  variant="light"
                  leftSection={<IconLink size={16} />}
                  disabled={matching || nothingLeftToMatch}
                  onClick={openLink}
                >
                  <Trans>Link source</Trans>
                </Button>
              )}
            </Box>
          </HoverTooltip>
          <HoverTooltip
            label={
              matching
                ? t`Auto-matching is already running.`
                : nothingLeftToMatch
                  ? t`Every enabled source is already linked.`
                  : t`Search the remaining sources for this title again. Sources already linked are left alone.`
            }
            maw={240}
          >
            <Box component="span" display="inline-flex">
              {fold >= 1 ? (
                <ActionIcon
                  variant="default"
                  size={30}
                  aria-label={t`Auto-match`}
                  disabled={matching || nothingLeftToMatch}
                  loading={autoMatch.isPending}
                  onClick={matchNow}
                >
                  <IconWand size={16} />
                </ActionIcon>
              ) : (
                <Button
                  size="xs"
                  variant="default"
                  leftSection={<IconWand size={16} />}
                  disabled={matching || nothingLeftToMatch}
                  loading={autoMatch.isPending}
                  onClick={matchNow}
                >
                  <Trans>Auto-match</Trans>
                </Button>
              )}
            </Box>
          </HoverTooltip>
          <Menu position="bottom-end" width={280} withinPortal sheetTitle={t`Sources`}>
            <Menu.Target>
              <ActionIcon variant="default" size={30} aria-label={t`More source actions`}>
                {scouting || measureSources.isPending ? <Loader size={12} /> : <IconDotsVertical size={19} />}
              </ActionIcon>
            </Menu.Target>
            <Menu.Dropdown>
              <Menu.Item
                leftSection={<IconColumns size={16} />}
                disabled={matching || comparable < 2}
                onClick={() => setCompareOpen(true)}
                aria-describedby={`${hintId}-compare`}
              >
                <Trans>Compare</Trans>
                <Text component="span" id={`${hintId}-compare`} aria-hidden {...menuHint}>
                  {matching
                    ? t`Auto-matching is still running. It'll be free in a moment.`
                    : comparable < 2
                      ? t`Needs at least two enabled sources to compare.`
                      : t`Fetch a sample of the same chapter from each source and rank them by scan quality.`}
                </Text>
              </Menu.Item>
              <Menu.Item
                leftSection={<IconRuler size={16} />}
                disabled={matching || scouting || measureSources.isPending || (mappings?.length ?? 0) === 0}
                onClick={() => measureSources.mutate()}
                aria-describedby={`${hintId}-measure`}
              >
                {scouting ? <Trans>Measuring…</Trans> : <Trans>Measure</Trans>}
                <Text component="span" id={`${hintId}-measure`} aria-hidden {...menuHint}>
                  {matching
                    ? t`Auto-matching is still running. It'll be free in a moment.`
                    : scout && !scout.running
                      ? t`Sample a few pages from three chapters on every enabled source and update each source's quality. Last run measured ${scoutMeasured} of ${scoutPlanned} samples.`
                      : t`Sample a few pages from three chapters on every enabled source and update each source's quality.`}
                </Text>
              </Menu.Item>
            </Menu.Dropdown>
          </Menu>
        </Group>
      </Group>

      {statusMounted && (
        <div
          className="source-match-status"
          data-open={matching || undefined}
          aria-hidden={!matching || undefined}
          onTransitionEnd={(e) => {
            if (!matching && e.propertyName === 'grid-template-rows') setStatusMounted(false)
          }}
        >
          <div className="source-match-status-inner">
            <div className="source-match-status-content">
              <StatusDot tone="info" live={matching} role={matching ? 'status' : undefined}>
                {mappings && mappings.length > 0 ? (
                  <Trans>Matching the remaining sources…</Trans>
                ) : (
                  <Trans>Searching sources for a match…</Trans>
                )}
              </StatusDot>
            </div>
          </div>
        </div>
      )}

      {foldCheck && folding && <FoldCheckProgress foldCheck={foldCheck} />}
      {!folding && numberingClashes.length > 0 && (
        <Callout
          tone="warn"
          mt="sm"
          mb="sm"
          title={t`Sources disagree on chapter numbering`}
        >
          {numberingClashes.length === 1 ? (
            <Text size="sm">
              <Trans>
                <Text span inherit fw={600}>
                  {sourceLabel(numberingClashes[0].sub)}
                </Text>{' '}
                lists sub-chapters (1.1, 1.2, …) where{' '}
                <Text span inherit fw={600}>
                  {sourceLabel(numberingClashes[0].whole)}
                </Text>{' '}
                lists whole chapters. Maki merges split chapters once their pages match; disabling one of the two sources removes the rest.
              </Trans>
            </Text>
          ) : (
            (() => {
              const involvedCount = new Set(numberingClashes.flatMap((p) => [p.sub, p.whole])).size
              return (
                <Stack gap={6}>
                  <Text size="sm">
                    <Trans>
                      {involvedCount} sources disagree on sub-chapters vs. whole chapters, so unmerged chapters appear as separate rows. Each row's badge below shows its side; disabling the sources you don't need removes the duplicates.
                    </Trans>
                  </Text>
                  <Box>
                    <Button
                      variant="subtle"
                      size="compact-xs"
                      px={6}
                      rightSection={clashesOpen ? <IconChevronUp size={13} /> : <IconChevronDown size={13} />}
                      aria-expanded={clashesOpen}
                      onClick={() => setClashesOpen((o) => !o)}
                    >
                      {clashesOpen ? (
                        <Trans>Hide pairs</Trans>
                      ) : (
                        <Trans>Show pairs ({numberingClashes.length})</Trans>
                      )}
                    </Button>
                  </Box>
                  {clashesOpen && (
                    <Group gap={6} wrap="wrap">
                      {numberingClashes.map((pair) => (
                        <LightBadge key={`${pair.sub}|${pair.whole}`} color="var(--warn)">
                          <Trans>
                            {sourceLabel(pair.sub)} → {sourceLabel(pair.whole)}
                          </Trans>
                        </LightBadge>
                      ))}
                    </Group>
                  )}
                </Stack>
              )
            })()
          )}
        </Callout>
      )}
      {sourceOrder && scouting && <MeasureProgress order={sourceOrder} />}
      {sourceOrder && showScoutResult && (
        <MeasureResult
          order={sourceOrder}
          label={(id) => sourceLabel(mappings?.find((m) => m.id === id)?.sourceName ?? '')}
          needsFlareSolverr={(id) => {
            const name = mappings?.find((m) => m.id === id)?.sourceName
            return sources?.find((s) => s.name === name)?.needsFlareSolverr ?? false
          }}
          busy={setOrderMode.isPending ? 'quality' : reorderMappings.isPending ? 'reorder' : null}
          onUseQuality={() => setOrderMode.mutate('quality', { onSuccess: dismissScout })}
          onReorder={() => {
            const rest = sourceOrder.order.filter((id) => !sourceOrder.qualityOrder.includes(id))
            reorderMappings.mutate(
              { seriesId, orderedMappingIds: [...sourceOrder.qualityOrder, ...rest] },
              { onSuccess: dismissScout },
            )
          }}
          onDismiss={dismissScout}
        />
      )}

      {!matching && failedSources.length > 0 && (
        <Callout tone="warn" role="alert" mb="sm" icon={IconAlertTriangle} title={t`Some sources could not be searched`} closeLabel={t`Dismiss`} onClose={() => queryClient.setQueryData(['sourcematch-failed', seriesId], [])}>
          <Trans>
            {failedNames} did not answer, so they may still carry this
            series. Run Auto-match again once they are back.
          </Trans>
        </Callout>
      )}

      {(mappings?.length ?? 0) === 0 && pendingRows.length === 0 ? (
        !matching && !mappingsFetching && (
          <EmptyState compact mood="asleep" title={t`No sources linked. Chapters cannot be synced or downloaded.`} />
        )
      ) : (
        // A persistent scrollbar, since a hover-to-reveal one gave no hint that columns were off the visible edge.
        // Fixed layout: every column but Source has a set width, and Source takes what is left.
        <Table.ScrollContainer
          minWidth={596}
          scrollAreaProps={{ type: 'always', scrollbars: 'x', offsetScrollbars: 'present' }}
        >
          <Table className="ops-table sources-table table-stack" layout="fixed">
            <Table.Thead>
            <Table.Tr>
              <Table.Th w={64}><Trans>Order</Trans></Table.Th>
              <Table.Th><Trans>Source</Trans></Table.Th>
              <Table.Th w={120}><Trans>Languages</Trans></Table.Th>
              <Table.Th w={112}><Trans>Quality</Trans></Table.Th>
              <Table.Th w={48} ta="center">
                <HoverTooltip label={t`Enabled for this series`} events={HEADER_TIP_EVENTS}>
                  <span className="sources-table-icon-head" tabIndex={0}>
                    <VisuallyHidden><Trans>Enabled</Trans></VisuallyHidden>
                    <IconPower size={16} aria-hidden />
                  </span>
                </HoverTooltip>
              </Table.Th>
              <Table.Th w={byQuality ? 80 : 144}><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>
            </Table.Tr>
            </Table.Thead>
            <Table.Tbody ref={tbodyRef}>
              <Reflow within={tbodyRef} kind="row">
              {(orderedMappings ?? []).map((m, index) => {
              const { sourceName: sourceKey } = m
              const sourceName = sourceLabel(sourceKey)
              const clashing = (side: 'sub' | 'whole', other: 'sub' | 'whole') =>
                formatList(numberingClashes.filter((c) => c[side] === sourceKey).map((c) => sourceLabel(c[other])))
              const wholeNames = clashing('sub', 'whole')
              const subNames = clashing('whole', 'sub')
              const open = expanded[m.id] ?? false
              const toggleDetails = () => setExpanded((prev) => ({ ...prev, [m.id]: !open }))
              const volumes = (directReleases ?? []).filter((r) => r.mappingId === m.id)
              const volumesLabel = volumesText(volumes) ?? plural(volumes.length, { one: '# release', other: '# releases' })
              const discoveredOn = m.discoveredAt ? formatDateTime(m.discoveredAt) : ''
              const detailsId = `${hintId}-details-${m.id}`
              const askRemove = () => {
                setRemoving(m)
                setDeleteFiles(false)
                setBinRefused(false)
              }
              const languages = (
                <MappingLanguages
                  mapping={m}
                  supported={sources?.find((s) => s.name === m.sourceName)?.supportsLanguageFilter ?? false}
                  onChange={(languageFilter) => updateMapping.mutate({ ...m, languageFilter })}
                />
              )
              const measuring = scoutProgressFor(m.id)
              const scoutCell = measuring && measuring.state !== 'done' && (
                <ScoutCell
                  progress={measuring}
                  needsFlareSolverr={sources?.find((s) => s.name === m.sourceName)?.needsFlareSolverr ?? false}
                />
              )
              const quality = scoutCell || (
                <MappingQuality
                  quality={qualities?.find((q) => q.mappingId === m.id)}
                  tier={sourceOrder?.tiers[m.id]}
                />
              )
              return (
              <Fragment key={m.sourceName}>
              <Table.Tr data-source={m.sourceName} data-reflow={`source:${m.sourceName}`} {...(byQuality ? {} : reorder.rowProps(index))}>
                <Table.Td data-stack="start">
                  {byQuality ? (
                    tryOrder.has(m.id) && (
                      <HoverTooltip
                        label={t`Downloads try the best-scoring source first. Switch to Manual priority to set the order yourself.`}
                        maw={260}
                      >
                        <Text size="sm" fw={600} tabIndex={0} pl={20} w="fit-content">
                          {i18n.number(tryOrder.get(m.id)!)}
                        </Text>
                      </HoverTooltip>
                    )
                  ) : (
                    <Group gap={4} wrap="nowrap">
                      <span className="sources-drag-handle" aria-hidden {...reorder.handleProps(index)}>
                        <IconGripVertical size={16} />
                      </span>
                      <Text size="sm" fw={600}>
                        {tryOrder.has(m.id) ? i18n.number(tryOrder.get(m.id)!) : null}
                      </Text>
                    </Group>
                  )}
                </Table.Td>
                <Table.Td data-stack="lead">
                  <Group gap="xs" wrap="nowrap" align="flex-start">
                    {SOURCE_ICONS[m.sourceName] && (
                        <Image
                            src={SOURCE_ICONS[m.sourceName]}
                            alt=""
                            w={16}
                            h={16}
                            mt={3}
                            fit="contain"
                            style={{
                              flex: '0 0 auto',
                              opacity: sourceDisabled(m.sourceName) ? 0.45 : 1,
                            }}
                        />
                    )}
                    {/* Wraps so the badges and the error drop below the name in a narrow column instead of spilling into Languages. */}
                    <Group gap={6} miw={0} style={{ rowGap: 4 }}>
                        <Text
                          fw={600}
                          size="sm"
                          truncate
                          c={sourceDisabled(m.sourceName) ? 'var(--ink-3)' : undefined}
                          {...(m.url
                            ? { component: 'a', href: m.url, target: '_blank', rel: 'noreferrer', className: 'source-name-link' }
                            : {})}
                        >
                          {sourceName}
                        </Text>
                        {sourceDisabled(m.sourceName) && (
                          <StatusDot tone="neutral" style={{ flexShrink: 0 }}>
                            <Trans>Source off</Trans>
                          </StatusDot>
                        )}
                        {!phone && m.origin && m.origin != "Unknown" && <HoverTooltip label={m.origin == "CrossId" ? t`Resolved using ID. High accuracy` : m.origin == "TitleSearch" ? t`Resolved using fuzzy title search. Medium accuracy` : t`Added manually`}>
                          <LightBadge data-settle="" color={ORIGIN_COLORS[m.origin] ?? 'var(--neutral)'} style={{ flexShrink: 0 }}>
                            {renderLabel(ORIGIN_LABELS[m.origin] ?? m.origin)}
                          </LightBadge>
                        </HoverTooltip>}
                        {volumes.length > 0 && (
                          <HoverTooltip label={t`${sourceName} hosts whole volumes. Open to grab one.`} maw={260}>
                            <button
                              type="button"
                              className="source-volumes-toggle"
                              aria-expanded={open}
                              aria-controls={open ? detailsId : undefined}
                              onClick={toggleDetails}
                            >
                              {volumesLabel}
                            </button>
                          </HoverTooltip>
                        )}
                        {!phone && m.discoveredAt && (
                          <HoverTooltip label={t`Found by the background search for new sources on ${discoveredOn}`}>
                            <LightBadge data-settle="" color="var(--neutral)" style={{ flexShrink: 0 }}>
                              <Trans>Found later</Trans>
                            </LightBadge>
                          </HoverTooltip>
                        )}
                        {byQuality && sourceOrder?.demoted[m.id] && (
                          <HoverTooltip
                            label={
                              sourceOrder.demoted[m.id] === 'unreliable'
                                ? t`Downloads from ${sourceName} keep failing, so it is tried after every other source whatever its quality.`
                                : t`The chapters sampled from ${sourceName} are much shorter than other sources' copies, so they look like previews. It is tried after every other source whatever its quality.`
                            }
                            maw={280}
                          >
                            <LightBadge color="var(--warn)" style={{ flexShrink: 0 }}>
                              <Trans>Tried last</Trans>
                            </LightBadge>
                          </HoverTooltip>
                        )}
                        {wholeNames && (
                          <HoverTooltip label={clashTip(wholeNames)}>
                            <LightBadge color="var(--warn)" style={{ flexShrink: 0 }}>
                              <Trans>Sub-chapters</Trans>
                            </LightBadge>
                          </HoverTooltip>
                        )}
                        {subNames && (
                          <HoverTooltip label={clashTip(subNames)}>
                            <LightBadge color="var(--warn)" style={{ flexShrink: 0 }}>
                              <Trans>Whole chapters</Trans>
                            </LightBadge>
                          </HoverTooltip>
                        )}
                        {m.lastError && (
                          <HoverTooltip label={m.lastError} maw={280}>
                            <LightBadge color="var(--danger)" tabIndex={0} style={{ flexShrink: 0 }}>
                              <Trans>Error</Trans>
                            </LightBadge>
                          </HoverTooltip>
                        )}
                        {phone && (
                          <div className="source-facts">
                            {scoutCell || (
                              <SourceFacts
                                off={!m.enabled}
                                tier={sourceOrder?.tiers[m.id]}
                                last={sourceOrder?.lastChapters?.[m.id]}
                              />
                            )}
                          </div>
                        )}
                    </Group>
                  </Group>
                </Table.Td>
                {!phone && <Table.Td>{languages}</Table.Td>}
                {!phone && <Table.Td>{quality}</Table.Td>}
                <Table.Td ta="center" data-stack="end">
                  <HoverTooltip
                    label={t`${sourceName} is switched off in Settings → Downloads → Sources. This series' setting is kept and applies again once it's back on.`}
                    maw={260}
                    disabled={!sourceDisabled(m.sourceName)}
                  >
                    {/* A disabled input fires no pointer events, so the tooltip has to hang off
                        a wrapper. Greyed, not flipped: the stored flag is left exactly as-is. */}
                    <Box component="span" display="inline-flex" style={{ verticalAlign: 'middle' }}>
                      <Switch
                        size="xs"
                        aria-label={t`${sourceName} enabled`}
                        checked={m.enabled}
                        disabled={sourceDisabled(m.sourceName)}
                        onChange={(e) =>
                          updateMapping.mutate({ ...m, enabled: e.currentTarget.checked })
                        }
                      />
                    </Box>
                  </HoverTooltip>
                  {phone && (
                    <SourceRowMenu
                      name={sourceName}
                      open={open}
                      onDetails={toggleDetails}
                      up={byQuality ? null : reorder.moveButton(m.id, index, -1, sourceName)}
                      down={byQuality ? null : reorder.moveButton(m.id, index, 1, sourceName)}
                      onRemove={askRemove}
                    />
                  )}
                </Table.Td>
                {!phone && <Table.Td className="sources-row-actions">
                  <Group gap={0} wrap="nowrap" justify="flex-end">
                  {!byQuality && (
                    <span className="sources-moves">
                      <ActionIcon variant="subtle" color="var(--neutral)" {...reorder.moveButton(m.id, index, -1, sourceName)}>
                        <IconArrowUp size={19} />
                      </ActionIcon>
                      <ActionIcon variant="subtle" color="var(--neutral)" {...reorder.moveButton(m.id, index, 1, sourceName)}>
                        <IconArrowDown size={19} />
                      </ActionIcon>
                    </span>
                  )}
                  <HoverTooltip label={open ? t`Hide details` : t`Details`}>
                    <ActionIcon
                      variant="subtle"
                      color="var(--neutral)"
                      data-row-action=""
                      aria-expanded={open}
                      aria-controls={open ? detailsId : undefined}
                      aria-label={t`Details for ${sourceName}`}
                      onClick={toggleDetails}
                    >
                      {open ? <IconChevronUp size={19} /> : <IconChevronDown size={19} />}
                    </ActionIcon>
                  </HoverTooltip>
                  <HoverTooltip label={t`Remove mapping`}>
                    <ActionIcon
                      variant="subtle"
                      color="var(--danger)"
                      data-row-action="danger"
                      data-reflow-focus
                      onClick={askRemove}
                      aria-label={t`Remove mapping for ${sourceName}`}
                    >
                      <IconTrash size={19} />
                    </ActionIcon>
                  </HoverTooltip>
                  </Group>
                </Table.Td>}
              </Table.Tr>
              {open && (
                <Table.Tr id={detailsId} className="sources-table-details" data-reflow={`source-details:${m.sourceName}`}>
                  <Table.Td colSpan={6}>
                    {phone && (
                      <Group gap="md" mb="xs">
                        {languages}
                        {quality}
                        {m.origin && m.origin !== 'Unknown' && (
                          <LightBadge color={ORIGIN_COLORS[m.origin] ?? 'var(--neutral)'}>
                            {renderLabel(ORIGIN_LABELS[m.origin] ?? m.origin)}
                          </LightBadge>
                        )}
                        {m.discoveredAt && (
                          <Text size="xs" c="var(--ink-3)">
                            <Trans>Found by the background search for new sources on {discoveredOn}</Trans>
                          </Text>
                        )}
                      </Group>
                    )}
                    <SourceMappingDetails mapping={m} />
                    {volumes.length > 0 && (
                      <Box mt="xs">
                        <SourceReleases seriesId={seriesId} releases={volumes} />
                      </Box>
                    )}
                  </Table.Td>
                </Table.Tr>
              )}
              </Fragment>
              )
              })}

              {/* Sources the matcher is still working through. These carry no mapping id — the rows
                  are written in one go when the run ends, and `sourceMatchFinished` is what swaps
                  each of these for the real thing. */}
              {pendingRows.map(({ name, state }) => (
                <Table.Tr
                  key={name}
                  data-source={name}
                  data-reflow={`source:${name}`}
                  className={state === 'Matched' ? 'source-row-found' : undefined}
                >
                  <Table.Td data-stack="start">
                    <Skeleton height={14} width={16} radius="sm" ml={{ base: 0, sm: 20 }} animate={state === 'Searching'} />
                  </Table.Td>
                  <Table.Td data-stack="lead">
                    <Group gap="xs" wrap="nowrap" align="flex-start">
                      {SOURCE_ICONS[name] && (
                        <Image
                          src={SOURCE_ICONS[name]}
                          alt=""
                          w={16}
                          h={16}
                          mt={3}
                          fit="contain"
                          style={{ flex: '0 0 auto' }}
                        />
                      )}
                      <Group gap={6} miw={0} style={{ rowGap: 4 }}>
                        <Text fw={600} size="sm" truncate>
                          {sourceLabel(name)}
                        </Text>
                        {state === 'Matched' ? (
                          <StatusDot tone="ok" style={{ flexShrink: 0 }}>
                            <Trans>Found</Trans>
                          </StatusDot>
                        ) : state === 'NoMatch' ? (
                          <StatusDot tone="neutral" style={{ flexShrink: 0 }}>
                            <Trans>No match</Trans>
                            <LeavesOnceRead
                              onRead={() => {
                                willLeave(`source:${name}`)
                                setFaded((prev) => ({ ...prev, [name]: true }))
                              }}
                            />
                          </StatusDot>
                        ) : state === 'Failed' ? (
                          <StatusDot tone="warn" style={{ flexShrink: 0 }}>
                            <Trans>Search failed</Trans>
                          </StatusDot>
                        ) : (
                          <StatusDot tone="info" live style={{ flexShrink: 0 }}>
                            <Trans>Searching</Trans>
                          </StatusDot>
                        )}
                      </Group>
                    </Group>
                  </Table.Td>
                  {!phone && <Table.Td>
                    <Skeleton height={12} width={28} radius="sm" animate={state === 'Searching'} />
                  </Table.Td>}
                  {!phone && <Table.Td>
                    <Skeleton height={20} width={72} radius="sm" animate={state === 'Searching'} />
                  </Table.Td>}
                  <Table.Td ta="center" data-stack="end">
                    <Skeleton height={16} width={30} radius="xl" mx="auto" animate={state === 'Searching'} />
                  </Table.Td>
                  {!phone && <Table.Td className="sources-row-actions">
                    <Group gap={6} wrap="nowrap" justify="flex-end" pr={3}>
                      <Skeleton height={22} width={22} radius="sm" animate={state === 'Searching'} />
                      <Skeleton height={22} width={22} radius="sm" animate={state === 'Searching'} />
                    </Group>
                  </Table.Td>}
                </Table.Tr>
              ))}
              </Reflow>
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}

      {!matching && suggestions.length > 0 && (
        <Stack gap="xs" mt="sm">
          <Text fw={600} size="sm">
            <Trans>Is this it?</Trans>
          </Text>
          {suggestions.map((n) => {
            const label = sourceLabel(n.sourceName)
            return (
              <Panel key={n.id} p="xs">
                <SeriesLine
                  size="lg"
                  title={
                    n.url ? (
                      <a href={n.url} target="_blank" rel="noreferrer" className="source-name-link">
                        {n.title}
                      </a>
                    ) : (
                      n.title
                    )
                  }
                  coverUrl={n.coverUrl ?? undefined}
                  meta={[n.author, n.language?.toUpperCase()]}
                  above={
                    <>
                      {SOURCE_ICONS[n.sourceName] && (
                        <Image src={SOURCE_ICONS[n.sourceName]} alt="" w={16} h={16} fit="contain" style={{ flex: '0 0 auto' }} />
                      )}
                      <Text size="xs" c="var(--ink-3)" fw={600} truncate>
                        {label}
                      </Text>
                      <StatusDot tone="neutral" style={{ flexShrink: 0 }}>
                        <Trans>No match</Trans>
                      </StatusDot>
                    </>
                  }
                  end={
                    <Group gap={6} wrap="nowrap">
                      <Button
                        size="xs"
                        variant="light"
                        leftSection={<IconLink size={16} />}
                        disabled={createMapping.isPending}
                        aria-label={t`Link ${n.title} on ${label}`}
                        onClick={() => link(n.sourceName, n.sourceSeriesId, n.url)}
                      >
                        <Trans>Link</Trans>
                      </Button>
                      <Button
                        size="xs"
                        variant="default"
                        disabled={dismissNearMiss.isPending}
                        aria-label={t`Dismiss ${n.title} on ${label}`}
                        onClick={() => dismissNearMiss.mutate(n.id)}
                      >
                        <Trans>Dismiss</Trans>
                      </Button>
                    </Group>
                  }
                >
                  {n.description && (
                    <Text size="xs" c="var(--ink-3)" lineClamp={2} mt={4}>
                      {n.description}
                    </Text>
                  )}
                </SeriesLine>
              </Panel>
            )
          })}
        </Stack>
      )}

      <LazyWindow>
        {removing !== null && !fallbackOpen && (
        <ConfirmDialog
          opened
          onClose={() => setRemoving(null)}
          title={t`Remove ${removingSourceName}?`}
          media={<SourceIcon name={removing.sourceName} label={removingSourceName} size={40} />}
          context={
            otherMappings > 0 ? (
              <Plural
                value={otherMappings}
                one={`From ${seriesTitle}, # other source stays`}
                other={`From ${seriesTitle}, # other sources stay`}
              />
            ) : (
              <Trans>From {seriesTitle}, its only source</Trans>
            )
          }
          items={removalItems()}
          confirmLabel={<Trans>Remove and clean up</Trans>}
          confirmDisabled={missingSnapshots.length > 0 || (binRefused && deleteFiles)}
          loading={removeMapping.isPending}
          onConfirm={() => removeWithCleanup()}
          alternative={{
            label: <Trans>Only unlink</Trans>,
            note: <Trans>Chapters and files stay as they are.</Trans>,
            onClick: () => {
              // Coming back from the second window starts over, not with the last choice.
              setDeleteFiles(false)
              setBinRefused(false)
              setFallbackOpen(true)
            },
          }}
        >
          {missingSnapshots.length > 0 && (
            <ModalNote tone="warn">
              <Stack gap="xs" align="flex-start">
                <Text size="sm" fw={600}>
                  <Trans>One refresh required</Trans>
                </Text>
                <Text size="sm">
                  <Trans>
                    {missingSnapshotNames} must record a chapter snapshot before Maki can safely
                    clean the list. Later source removals use the stored snapshots and make no
                    source requests.
                  </Trans>
                </Text>
                <Button
                  size="xs"
                  variant="light"
                  leftSection={<IconRefresh size={16} />}
                  loading={refreshSnapshots.isPending}
                  onClick={() => {
                    if (!removing) return
                    refreshSnapshots.mutate({ seriesId, excludeMappingId: removing.id }, {
                      onSuccess: () =>
                        notifications.show({
                          message: now`Chapter snapshots refreshed`,
                          color: 'var(--ok)',
                        }),
                    })
                  }}
                >
                  <Trans>Refresh chapters</Trans>
                </Button>
              </Stack>
            </ModalNote>
          )}
          {binRefused && deleteFiles && (
            <PermanentDeleteFallback loading={removeMapping.isPending} onConfirm={() => removeWithCleanup(true)} />
          )}
        </ConfirmDialog>
        )}
      </LazyWindow>

      <LazyWindow>
        {fallbackOpen && (
        <ConfirmDialog
          opened
          onClose={() => setFallbackOpen(false)}
          title={t`Only unlink ${removingSourceName}?`}
          media={removing && <SourceIcon name={removing.sourceName} label={removingSourceName} size={40} />}
          description={
            <Trans>Its chapters and files stay as they are, and Maki won't link it again on its own.</Trans>
          }
          confirmLabel={<Trans>Remove source only</Trans>}
          loading={deleteMapping.isPending}
          onConfirm={() =>
            removing &&
            deleteMapping.mutate(
              { id: removing.id, seriesId },
              {
                onSuccess: () => {
                  notifications.show({
                    message: now`Source removed without cleanup`,
                    color: 'var(--warn)',
                  })
                  setFallbackOpen(false)
                  setRemoving(null)
                },
              },
            )
          }
        />
        )}
      </LazyWindow>

      <LazyWindow>
        {modalOpen && (
        <Modal
          opened
          onClose={() => setModalOpen(false)}
          title={<ModalHeading title={t`Link a source`} />}
          size={MODAL_SIZE.default}
        >
          <Stack>
            <Group grow>
              <Select
                label={t`Source`}
                data={
                  unmappedSources?.map((s) => ({ value: s.name, label: s.displayName })) ?? []
                }
                value={sourceName}
                onChange={setSourceName}
              />
              <SearchInput
                label={t`Search or paste a series URL`}
                value={query}
                onClear={() => setQuery('')}
                onChange={(e) => setQuery(e.currentTarget.value)}
              />
            </Group>
            {otherEnglishTitles.length > 0 && (
              <Group gap={6} wrap="wrap">
                <Text size="xs" c="var(--ink-3)"><Trans>Search for</Trans></Text>
                {[seriesTitle, ...otherEnglishTitles].map((title) => (
                  <Button
                    key={title}
                    size="compact-xs"
                    variant={query.trim() === title ? 'light' : 'default'}
                    onClick={() => setQuery(title)}
                    maw="100%"
                  >
                    <Text span size="xs" truncate>{title}</Text>
                  </Button>
                ))}
              </Group>
            )}
            <Stack gap="xs" aria-busy={searching || undefined}>
              {/* Framed like the results and as many as a search usually brings, so the dialog is at
                  its full height before they land. */}
              {searching &&
                Array.from({ length: 6 }, (_, i) => (
                  <Panel key={i} p="xs" aria-hidden>
                    <Group wrap="nowrap">
                      <Skeleton w={48} h={72} radius="var(--radius-thumb)" />
                      <Stack gap={6} style={{ flex: 1 }}>
                        <Skeleton height={12} width="60%" radius="sm" />
                        <Skeleton height={10} width="85%" radius="sm" />
                      </Stack>
                    </Group>
                  </Panel>
                ))}
              {pastedUrl && resolved && (
                <Panel p="xs">
                  <SeriesLine
                    size="lg"
                    data-card="xs"
                    title={resolved.title}
                    coverUrl={resolved.coverUrl ?? undefined}
                    onOpen={() => link(resolved.sourceName, resolved.sourceSeriesId, resolved.url)}
                    meta={[resolved.url]}
                    pills={<LightBadge color="var(--neutral)">{resolved.displayName}</LightBadge>}
                  />
                </Panel>
              )}
              {pastedUrl && resolveError && <Note tone="danger" role="alert">{errorText(resolveError)}</Note>}
              {pastedUrl && unrecognised && can('Admin') && (
                <Group>
                  {ownerOfHost?.custom ? (
                    <Button
                      size="xs"
                      variant="default"
                      leftSection={<IconPencil size={16} />}
                      onClick={() => setSetupSite({ editId: ownerOfHost.custom!.id })}
                    >
                      <Trans>Edit {ownerOfHost.displayName}</Trans>
                    </Button>
                  ) : (
                    <Button size="xs" variant="default" onClick={() => setSetupSite({ setupUrl: pastedUrl })}>
                      <Trans>Set up this site as a source</Trans>
                    </Button>
                  )}
                </Group>
              )}
              {!searching && !pastedUrl && !results && searchError && (
                <ListError title={t`Couldn't search for that title`} error={searchError} onRetry={searchAgain} />
              )}
              {!searching && !pastedUrl && results?.map((r) => (
                <Panel key={r.sourceSeriesId} p="xs">
                  <SeriesLine
                    size="lg"
                    data-card="xs"
                    title={r.title}
                    coverUrl={r.coverUrl ?? undefined}
                    onOpen={() => sourceName && link(sourceName, r.sourceSeriesId, r.url)}
                    meta={[r.url]}
                    end={
                      r.url && (
                        <HoverTooltip label={t`Open the page to check it's the right series`}>
                          <ActionIcon
                            component="a"
                            href={r.url}
                            target="_blank"
                            rel="noreferrer"
                            variant="subtle"
                            aria-label={t`Open source page`}
                          >
                            <IconExternalLink size={16} />
                          </ActionIcon>
                        </HoverTooltip>
                      )
                    }
                  />
                </Panel>
              ))}
              {sourceName && debounced.trim().length > 1 && results?.length === 0 && !isFetching && (
                <EmptyState compact mood="asleep" title={t`No results.`} />
              )}
            </Stack>
          </Stack>
          <ModalFooter
            status={createMapping.isPending ? <Trans>Linking and listing chapters…</Trans> : undefined}
          >
            <Button variant="default" onClick={() => setModalOpen(false)}>
              <Trans>Close</Trans>
            </Button>
          </ModalFooter>
        </Modal>
        )}
      </LazyWindow>

      <LazyWindow>
        {compareOpen && (
          <LazySourceCompareModal
            seriesId={seriesId}
            opened
            onClose={() => setCompareOpen(false)}
          />
        )}
      </LazyWindow>
      <LazyWindow>
        {can('Admin') && setupSite !== null && (
          <LazyManageSourcesModal
            opened
            onClose={() => setSetupSite(null)}
            wizard={setupSite}
            closeWithWizard
            // The failed resolve is asked again, so the Link a source modal offers the new source.
            onCustomSaved={() => void queryClient.invalidateQueries({ queryKey: ['resolve-source', pastedUrl] })}
          />
        )}
      </LazyWindow>
    </>
  )
})

/** Reading time, so not shortened by Faster animations. */
const NO_MATCH_MS = 1000

/** Drawn with a result that is only there to be read. */
function LeavesOnceRead({ onRead }: { onRead: () => void }) {
  useTimeout(onRead, NO_MATCH_MS, { autoInvoke: true })
  return null
}

/** A source's one line on a phone: its kind, and the last chapter it lists. */
function SourceFacts({ off, tier, last }: { off: boolean; tier: QualityTierName | undefined; last: number | undefined }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const chapter = last === undefined ? null : formatDecimal(last)
  return (
    <MetaList
      inline
      items={[off ? t`Off` : tier && renderLabel(QUALITY_TIER_LABELS[tier]), chapter !== null && t`to ch. ${chapter}`]}
    />
  )
}

type MoveButton = ReturnType<ReturnType<typeof useRowReorder>['moveButton']>

/** What a source's row offers on a phone, where it has room for its switch and one button. */
function SourceRowMenu({
  name,
  open,
  onDetails,
  up,
  down,
  onRemove,
}: {
  name: string
  open: boolean
  onDetails: () => void
  /** Null while downloads go by quality, when there is no order to set. */
  up: MoveButton | null
  down: MoveButton | null
  onRemove: () => void
}) {
  const { t } = useLingui()
  return (
    <Menu position="bottom-end" withinPortal sheetTitle={name}>
      <Menu.Target>
        <OverflowButton data-reflow-focus aria-label={t`Actions for ${name}`} />
      </Menu.Target>
      <Menu.Dropdown>
        {up && (
          <Menu.Item leftSection={<IconArrowUp size={16} />} disabled={up['data-disabled']} onClick={up.onClick}>
            <Trans>Move up</Trans>
          </Menu.Item>
        )}
        {down && (
          <Menu.Item leftSection={<IconArrowDown size={16} />} disabled={down['data-disabled']} onClick={down.onClick}>
            <Trans>Move down</Trans>
          </Menu.Item>
        )}
        <Menu.Item leftSection={open ? <IconChevronUp size={16} /> : <IconChevronDown size={16} />} onClick={onDetails}>
          {open ? <Trans>Hide details</Trans> : <Trans>Details</Trans>}
        </Menu.Item>
        <Menu.Divider />
        <Menu.Item color="var(--danger)" leftSection={<IconTrash size={16} />} onClick={onRemove}>
          <Trans>Remove mapping</Trans>
        </Menu.Item>
      </Menu.Dropdown>
    </Menu>
  )
}

/** What a row keeps out of its own line: the id on the source, when its chapters were last checked, and the last error. */
function SourceMappingDetails({ mapping }: { mapping: SourceMappingDto }) {
  const checked = mapping.lastRefresh ? formatRecentDate(mapping.lastRefresh) : null
  return (
    // Sticky so the details stay in view when a narrow screen has the table scrolled sideways.
    <Stack
      gap={6}
      py={4}
      style={{ position: 'sticky', insetInlineStart: 8, width: 'fit-content', maxWidth: 'min(100%, calc(100vw - 112px))' }}
    >
      <Group gap="xs" wrap="nowrap" miw={0}>
        <Text size="xs" c="var(--ink-3)" style={{ flexShrink: 0 }}>
          <Trans>Source ID</Trans>
        </Text>
        <MonoValue value={mapping.sourceSeriesId} href={mapping.url ?? undefined} copy fz="var(--mantine-font-size-xs)" />
      </Group>
      <Text
        size="xs"
        c="var(--ink-3)"
        title={mapping.lastRefresh ? formatDateTime(mapping.lastRefresh) : undefined}
      >
        {checked ? <Trans>Chapters last checked {checked}</Trans> : <Trans>Chapters never checked</Trans>}
      </Text>
      {mapping.lastError && <Note tone="danger">{mapping.lastError}</Note>}
    </Stack>
  )
}

/**
 * The source's tier, then the median width and compression of its recently measured chapters of
 * the series. The tier is shown because best quality first compares it before the score.
 */
function MappingQuality({ quality, tier }: { quality: SourceQualityDto | undefined; tier: QualityTierName | undefined }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  return (
    <Stack gap={3} align="flex-start">
      {tier && (
        <HoverTooltip
          label={t`Best quality first compares a source's tier before its measured quality, in the order the series' upgrade profile ranks tiers.`}
          maw={260}
        >
          <LightBadge color={QUALITY_TIER_COLOR[tier]} style={{ flexShrink: 0 }}>
            {renderLabel(QUALITY_TIER_LABELS[tier])}
          </LightBadge>
        </HoverTooltip>
      )}
      {/* Under a tier pill an unmeasured source shows nothing; the dash only fills an otherwise empty cell. */}
      {(quality || !tier) && <MappingMeasurement quality={quality} />}
    </Stack>
  )
}

function MappingMeasurement({ quality }: { quality: SourceQualityDto | undefined }) {
  const { t, i18n } = useLingui()
  if (!quality) {
    return (
      <HoverTooltip label={t`Nothing downloaded or sampled from this source yet.`}>
        <Text size="xs" c="var(--ink-3)">
          –
        </Text>
      </HoverTooltip>
    )
  }

  const width = i18n.number(quality.medianWidth)
  const bpp = i18n.number(quality.bitsPerPixel, { maximumFractionDigits: 2 })
  const count = quality.samples
  const measured = formatDateTime(quality.latestUtc)
  const lines = [
    plural(count, {
      one: `Median of # measured chapter: ${width}px wide, ${bpp} bits per pixel (JPG equivalent).`,
      other: `Median of # measured chapters: ${width}px wide, ${bpp} bits per pixel (JPG equivalent).`,
    }),
    t`Last measured ${measured}.`,
  ]
  if (quality.resolutionPoints != null && quality.compressionPoints != null) {
    const resolution = signedNumber(i18n, quality.resolutionPoints)
    const compression = signedNumber(i18n, quality.compressionPoints)
    lines.push(t`Resolution ${resolution}, compression ${compression} under this series' profile.`)
  }
  if (!quality.reliable) {
    lines.push(t`Too few or too old to trust yet, so upgrade scans still sample this source first.`)
  }

  return (
    <HoverTooltip label={lines.join(' ')} maw={280}>
      <Text size="xs" c={quality.reliable ? undefined : 'var(--ink-3)'} style={{ whiteSpace: 'nowrap' }}>
        <Trans>
          {width}px, {bpp} bpp
        </Trans>
      </Text>
    </HoverTooltip>
  )
}

function signedNumber(i18n: { number: (n: number) => string }, n: number) {
  return n > 0 ? `+${i18n.number(n)}` : i18n.number(n)
}

/**
 * Drag and Move up/down for the manual order. A move shows at once and the save waits for a short
 * pause, so a run of clicks is one write and two writes never race each other to the server.
 */
function useRowReorder(seriesId: number, rows: SourceMappingDto[] | undefined) {
  const { t } = useLingui()
  const queryClient = useQueryClient()
  const reorderMappings = useReorderMappings()
  const moveFocus = useReorderFocus()
  const [drag, setDrag] = useState<{ from: number; to: number } | null>(null)
  const pending = useRef<number[] | null>(null)
  const timer = useRef<number | undefined>(undefined)

  const flush = () => {
    window.clearTimeout(timer.current)
    const ids = pending.current
    pending.current = null
    if (!ids) return
    reorderMappings
      .mutateAsync({ seriesId, orderedMappingIds: ids })
      .catch(() => queryClient.invalidateQueries({ queryKey: ['sourcemappings', seriesId] }))
  }
  const flushRef = useRef(flush)
  flushRef.current = flush
  useEffect(() => () => flushRef.current(), [])

  const commit = (from: number, to: number) => {
    if (!rows || from === to) return
    const ids = rows.map((r) => r.id)
    const [moved] = ids.splice(from, 1)
    ids.splice(to, 0, moved)
    void queryClient.cancelQueries({ queryKey: ['sourcemappings', seriesId] })
    queryClient.setQueryData<SourceMappingDto[]>(['sourcemappings', seriesId], (old) =>
      old?.map((m) => ({ ...m, priority: ids.indexOf(m.id) + 1 })),
    )
    pending.current = ids
    window.clearTimeout(timer.current)
    timer.current = window.setTimeout(flush, 600)
  }

  const count = rows?.length ?? 0
  return {
    moveButton: (id: number, index: number, delta: -1 | 1, label: string) => ({
      'aria-label': delta < 0 ? t`Move ${label} up` : t`Move ${label} down`,
      ...moveFocus(`${id}:${delta}`, index + delta < 0 || index + delta >= count, () => {
        commit(index, index + delta)
        const position = index + delta + 1
        const total = count
        announce(t`${label} moved to position ${position} of ${total}`)
      }),
    }),
    handleProps: (index: number) => ({
      draggable: true,
      onDragStart: (e: DragEvent<HTMLElement>) => {
        const row = e.currentTarget.closest('tr')
        e.dataTransfer.effectAllowed = 'move'
        e.dataTransfer.setData('text/plain', String(index))
        if (row) e.dataTransfer.setDragImage(row, 24, row.offsetHeight / 2)
        setDrag({ from: index, to: index })
      },
      onDragEnd: () => setDrag(null),
    }),
    rowProps: (index: number) => ({
      'data-dragging': drag?.from === index || undefined,
      'data-drop': drag && drag.to === index && drag.from !== index ? (drag.to < drag.from ? 'before' : 'after') : undefined,
      onDragOver: (e: DragEvent<HTMLTableRowElement>) => {
        if (!drag) return
        e.preventDefault()
        e.dataTransfer.dropEffect = 'move'
        if (drag.to !== index) setDrag({ from: drag.from, to: index })
      },
      onDrop: (e: DragEvent<HTMLTableRowElement>) => {
        if (!drag) return
        e.preventDefault()
        commit(drag.from, drag.to)
        setDrag(null)
      },
    }),
  }
}

/**
 * The languages one mapping lists chapters in.
 *
 * Adding a language is not just "more chapters": chapter identity is (number, language), so each
 * one adds its own row per chapter number and its own wanted/missing count, and each downloads to
 * its own file. Hence the warning rather than a bare picker.
 */
function MappingLanguages({
  mapping,
  supported,
  onChange,
}: {
  mapping: SourceMappingDto
  /** Whether the source honours a filter at all. */
  supported: boolean
  onChange: (languageFilter: string | null) => void
}) {
  const { t } = useLingui()
  const languageOptions = useLanguageOptions()
  const sourceLabel = useSourceLabel()
  const { sourceName: sourceKey } = mapping
  const sourceName = sourceLabel(sourceKey)
  // Null means the source default, which is English — not "every language". An untouched mapping
  // has to keep listing what it listed before.
  const selected = (mapping.languageFilter ?? 'en')
    .split(',')
    .map((code) => code.trim().toLowerCase())
    .filter(Boolean)

  if (!supported) {
    return (
      <HoverTooltip
        label={t`${sourceName} publishes one language per series, so there is nothing to filter.`}
        maw={240}
      >
        <Text size="xs" c="var(--ink-3)">
          {selected.join(', ') || 'en'}
        </Text>
      </HoverTooltip>
    )
  }

  // Almost every mapping holds one code, so the cell shows text and the picker lives in a popover
  // where it has room. Inline, its search field wrapped under the pill and doubled the row height.
  return (
    <Popover width={260} trapFocus position="bottom-start" withArrow shadow="md">
      <Group gap={4} wrap="nowrap">
        <HoverTooltip
          label={plural(selected.length, { one: '#× chapter row', other: '#× chapter rows' })}
          disabled={selected.length < 2}
        >
          <Text size="xs" truncate title={selected.join(', ')}>
            {selected.join(', ')}
          </Text>
        </HoverTooltip>
        <Popover.Target>
          <ActionIcon
            variant="subtle"
            color="var(--ink-3)"
            data-row-action
            aria-label={t`Change chapter languages for ${sourceName}`}
            style={{ flexShrink: 0 }}
          >
            <IconPencil size={18} />
          </ActionIcon>
        </Popover.Target>
      </Group>
      <Popover.Dropdown>
        <MultiSelect
          data-autofocus
          label={t`Chapter languages`}
          size="xs"
          data={languageOptions}
          value={selected}
          searchable
          comboboxProps={{ withinPortal: false }}
          // The picker is not a whitelist: a site can carry a code this list has never heard of, and
          // typing it has to work rather than being silently unavailable.
          onChange={(codes) => {
            const next = codes.length === 0 ? ['en'] : codes
            onChange(next.length === 1 && next[0] === 'en' ? null : next.join(','))
          }}
          description={
            selected.length > 1
              ? plural(selected.length, { one: '#× chapter row', other: '#× chapter rows' })
              : t`Each language adds its own chapter rows and files.`
          }
        />
      </Popover.Dropdown>
    </Popover>
  )
}

/** Codes the multi-language sources here actually publish. */
const LANGUAGE_CODES = [
  'en', 'es', 'es-la', 'pt-br', 'fr', 'de', 'it', 'ru', 'pl', 'tr', 'ar', 'id', 'th', 'vi', 'ko',
  'zh', 'ja',
]

/**
 * Display labels for the codes above. A module evaluates once, so this holds descriptors rather
 * than strings and renders them through `useLanguageOptions` below.
 */
const LANGUAGE_LABELS: Record<string, MessageDescriptor> = {
  en: msg`English`,
  es: msg`Spanish`,
  'es-la': msg`Spanish (LATAM)`,
  'pt-br': msg`Portuguese (Brazil)`,
  fr: msg`French`,
  de: msg`German`,
  it: msg`Italian`,
  ru: msg`Russian`,
  pl: msg`Polish`,
  tr: msg`Turkish`,
  ar: msg`Arabic`,
  id: msg`Indonesian`,
  th: msg`Thai`,
  vi: msg`Vietnamese`,
  ko: msg`Korean`,
  zh: msg`Chinese`,
  ja: msg`Japanese`,
}

function useLanguageOptions() {
  const { _, i18n } = useLinguiReact()
  return useMemo(
    () => LANGUAGE_CODES.map((value) => ({ value, label: _(LANGUAGE_LABELS[value]) })),
    [_, i18n.locale],
  )
}
