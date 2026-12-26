import { Menu } from '../../components/ui/Menu'
import { Modal } from '../../components/ui/Modal'
import { SearchInput } from '../../components/ui/SearchInput'
import { errorText } from '../../api/errorText'
import { useEffect, useMemo, useState } from 'react'
import { randomUUID } from '../../lib/uuid'
import { fuzzyFilter, titleIndex } from '../../lib/fuzzySearch'
import { useQueryClient } from '@tanstack/react-query'
import { Button, Group, Skeleton, Stack, Tabs, Text } from '@mantine/core'
import {
  IconBan, IconBook, IconBooks, IconClockPause, IconCompass, IconEyeCheck, IconEyeOff, IconRestore,
  IconStarFilled, IconThumbDown, IconThumbUp, IconX, type Icon,
} from '../../lib/icons'
import { OverflowButton } from '../../components/ui/OverflowButton'
import { SignalStatus, type SignalStatusInfo } from './SignalStatus'
import { Trans, useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import type { FeedbackState } from '../../api/recommendationFeedback'
import {
  useFeedbackLab, useFeedbackStates, useMutateFeedback, useMutateSignalOverride, useSignalOverrides,
} from '../../api/recommendationFeedback'
import { useAnimeSignals, useSyncAnimeSignals } from '../../api/animeSignals'
import { AnimeSignalRow, AnimeSignalsStatusLine, useAnimeRoleFilters } from './AnimeSignalsSection'
import type { RoleFilter } from './AnimeSignalsSection'
import { Thumb } from '../../components/ui/Thumb'
import { formatRecentDate } from '../../format'
import { useRatingFormat } from '../../api/ratings'
import { useLabel } from '../../i18n-context'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { Callout } from '../../components/ui/Callout'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListState, SkeletonRows, listState } from '../../components/ui/ListState'
import { TagChip, TagChips } from '../../components/ui/TagChip'
import { SortControl } from '../../components/ListControls'

/** Wire values of a feedback state's `exposure` field, labeled for display. */
const EXPOSURE_LABELS: Record<string, MessageDescriptor> = {
  manga: msg`manga`,
  anime: msg`anime`,
  unspecified: msg`unspecified`,
}

type Filter = 'all' | 'rated' | 'thumbs' | 'hidden' | 'exposed' | 'excluded' | 'added'

interface Row {
  id: number
  title: string
  genres: string[]
  coverUrl: string | null
  rating: number | null
  isRead: boolean
  onShelf: boolean
  addedByYou: boolean
  excluded: boolean
  state: FeedbackState | null
  changedAt: number
}

/**
 * Every title that steers the ranking, and the one control each of them needs.
 *
 * The shelf and the feedback states are separate stores, so a title can appear in either or both;
 * they are merged on the catalogue id here rather than joined on the server, which would mean
 * paging two collections against one cursor. An Anime tab sits beside it when the capability is on,
 * holding the full anime-signal list the Taste tab's panel only summarizes.
 */
export function ManageSignalsModal({ opened, onClose, initialTab = 'titles' }: {
  opened: boolean
  onClose: () => void
  initialTab?: 'titles' | 'anime'
}) {
  const { t } = useLingui()
  const [tab, setTab] = useState<'titles' | 'anime'>(initialTab)
  const [cursor, setCursor] = useState<number | undefined>()
  const [search, setSearch] = useState('')
  const [filter, setFilter] = useState<Filter>('all')
  const [sort, setSort] = useState<'recent' | 'title'>('recent')
  const [actionError, setActionError] = useState('')
  const [pending, setPending] = useState<Set<number>>(new Set())

  const labQuery = useFeedbackLab()
  const lab = labQuery.data
  const [tabSwitched, setTabSwitched] = useState(false)
  useEffect(() => {
    if (opened) setTab(initialTab)
    else setTabSwitched(false)
  }, [opened, initialTab])
  const statesQuery = useFeedbackStates(cursor, 'recent')
  const states = statesQuery.data
  const { data: overrides } = useSignalOverrides()
  const feedback = useMutateFeedback()
  const signal = useMutateSignalOverride()

  // Accumulated feedback pages, tagged with the revision they were read at. A page from a newer
  // revision replaces the pile rather than merging into it, so rows the server dropped go with
  // it. Keyed on the page itself, never on `opened`: clearing on open left the pile empty whenever
  // the first page was already cached, since a cached page never re-fires the merge.
  const [loaded, setLoaded] = useState<{ revision: string; items: FeedbackState[] }>({ revision: '', items: [] })
  const revision = `${states?.feedbackRevision ?? 0}:${states?.signalRevision ?? 0}`
  useEffect(() => {
    if (!states) return
    setLoaded((prev) => {
      const base = prev.revision === revision ? prev.items : []
      const merged = new Map(base.map((item) => [item.mangaBakaId, item]))
      for (const item of states.items) merged.set(item.mangaBakaId, item)
      return { revision, items: [...merged.values()] }
    })
  }, [states, revision])
  useEffect(() => { setCursor(undefined) }, [revision])

  const rows = useMemo<Row[]>(() => {
    const byId = new Map<number, Row>()
    for (const source of lab?.sources ?? []) {
      byId.set(source.mangaBakaId, {
        id: source.mangaBakaId,
        title: source.title,
        genres: source.genres ?? [],
        coverUrl: source.coverUrl,
        rating: source.rating,
        isRead: source.isRead,
        onShelf: true,
        addedByYou: source.addedAtUtc !== null,
        excluded: source.excluded,
        state: null,
        changedAt: 0,
      })
    }
    for (const state of loaded.items) {
      const existing = byId.get(state.mangaBakaId)
      byId.set(state.mangaBakaId, {
        id: state.mangaBakaId,
        title: state.title ?? existing?.title ?? '',
        genres: existing?.genres.length ? existing.genres : state.genres ?? [],
        coverUrl: existing?.coverUrl ?? state.coverUrl,
        rating: existing?.rating ?? null,
        isRead: existing?.isRead ?? false,
        onShelf: existing?.onShelf ?? false,
        addedByYou: existing?.addedByYou ?? false,
        excluded: existing?.excluded ?? false,
        state,
        changedAt: state.updatedAtUtc ? new Date(state.updatedAtUtc).getTime() : 0,
      })
    }
    const all = [...byId.values()]
    return sort === 'title'
      ? all.sort((a, b) => a.title.localeCompare(b.title))
      : all.sort((a, b) => b.changedAt - a.changedAt || a.title.localeCompare(b.title))
  }, [lab, loaded.items, sort])

  const counts = useMemo(() => ({
    all: rows.length,
    rated: rows.filter((row) => row.rating !== null).length,
    thumbs: rows.filter((row) => row.state && row.state.sentiment !== 'none').length,
    hidden: rows.filter((row) => row.state && row.state.suppression !== 'none').length,
    exposed: rows.filter((row) => (row.state?.exposure.length ?? 0) > 0).length,
    excluded: rows.filter((row) => row.excluded).length,
    added: rows.filter((row) => row.addedByYou).length,
  }), [rows])

  const rowTitles = useMemo(() => titleIndex(rows, (row) => [row.title]), [rows])
  const visible = useMemo(() => {
    const filtered = rows.filter((row) => {
      switch (filter) {
        case 'rated': return row.rating !== null
        case 'thumbs': return !!row.state && row.state.sentiment !== 'none'
        case 'hidden': return !!row.state && row.state.suppression !== 'none'
        case 'exposed': return (row.state?.exposure.length ?? 0) > 0
        case 'excluded': return row.excluded
        case 'added': return row.addedByYou
        default: return true
      }
    })
    return fuzzyFilter(filtered, search, rowTitles)
  }, [rows, rowTitles, search, filter])

  async function run(id: number, work: () => Promise<unknown>) {
    setActionError('')
    setPending((prev) => new Set(prev).add(id))
    try {
      await work()
    } catch (cause) {
      setActionError(errorText(cause))
    } finally {
      setPending((prev) => {
        const next = new Set(prev)
        next.delete(id)
        return next
      })
    }
  }

  const clear = (row: Row, action: ClearAction | 'hide') =>
    run(row.id, () => feedback.mutateAsync({
      id: row.id, action, expectedRevision: row.state?.revision ?? 0,
      clientMutationId: randomUUID(),
    }))

  const setExcluded = (row: Row, ignoreAsSeed: boolean) =>
    run(row.id, () => signal.mutateAsync({
      id: row.id, ignoreAsSeed, clientMutationId: randomUUID(),
      expectedRevision: overrides?.find((item) => item.mangaBakaId === row.id)?.revision ?? 0,
    }))

  const filters: { value: Filter; label: string; count: number }[] = [
    { value: 'all', label: t`All`, count: counts.all },
    { value: 'rated', label: t`Rated`, count: counts.rated },
    { value: 'thumbs', label: t`Thumbs`, count: counts.thumbs },
    { value: 'hidden', label: t`Hidden`, count: counts.hidden },
    { value: 'exposed', label: t`Seen elsewhere`, count: counts.exposed },
    { value: 'excluded', label: t`Excluded`, count: counts.excluded },
    { value: 'added', label: t`Added by you`, count: counts.added },
  ]

  const shown = visible.length
  const total = rows.length
  // The first feedback page and the shelf both have to land before the list means anything; a
  // later page loading keeps the rows already merged.
  const titlesQuery = {
    data: lab && (states || cursor !== undefined) ? visible : undefined,
    isError: labQuery.isError || statesQuery.isError,
    error: labQuery.isError ? labQuery.error : statesQuery.error,
    refetch: () => Promise.all([labQuery.refetch(), statesQuery.refetch()]),
  }
  const titlesPhase = listState(titlesQuery)
  const filterLabel = filters.find((item) => item.value === filter)?.label ?? ''
  const clearFilters = () => {
    setSearch('')
    setFilter('all')
  }

  return (
    <Modal
      opened={opened} onClose={onClose} size={MODAL_SIZE.wide} radius="lg"
      closeButtonProps={{ 'aria-label': t`Close` }}
      title={<ModalHeading title={<Trans>Manage signals</Trans>} />}
    >
      <Tabs
        className="tab-stage"
        data-tab-switched={tabSwitched || undefined}
        value={tab}
        onChange={(value) => {
          const next = value === 'anime' ? 'anime' : 'titles'
          if (next !== tab) setTabSwitched(true)
          setTab(next)
        }}
        variant="unstyled"
        classNames={{ list: 'series-tabs sub-tabs', tab: 'series-tab' }}
      >
        <Tabs.List>
          <Tabs.Tab value="titles"><Trans>Titles</Trans></Tabs.Tab>
          {lab?.capabilities.animeSignals && (
            <Tabs.Tab value="anime"><Trans>Anime</Trans></Tabs.Tab>
          )}
        </Tabs.List>

        <Tabs.Panel value="titles">
          <Stack gap="sm">
            <Group gap="sm" align="center" justify="space-between" wrap="wrap">
              <SearchInput
                value={search} onChange={(event) => setSearch(event.currentTarget.value)} onClear={() => setSearch('')}
                placeholder={t`Search titles`}
                w={240} aria-label={t`Search titles`}
              />
              <SortControl
                value={sort}
                onChange={setSort}
                options={[
                  { value: 'recent', label: t`Recently changed`, direction: 'desc' },
                  { value: 'title', label: t`Title`, direction: 'asc' },
                ]}
              />
            </Group>
            <SegmentFilters
              value={filter}
              onChange={(value) => setFilter(value as Filter)}
              items={filters}
              pending={titlesPhase !== 'ready' && titlesPhase !== 'empty'}
            />

            {actionError && (
              <Callout tone="danger" role="alert">
                <Trans>{actionError} Refresh the page and try again.</Trans>
              </Callout>
            )}

            <ListState
              query={titlesQuery}
              skeleton={<SkeletonRows rows={5} height={62} gap={18} />}
              errorTitle={t`Couldn't load your signals`}
              empty={
                total === 0 ? (
                  <EmptyState
                    compact
                    framed
                    mood="asleep"
                    title={t`No titles yet`}
                    description={t`Rate, thumb or hide a title and it shows here.`}
                  />
                ) : (
                  <EmptyState
                    compact
                    framed
                    mood="asking"
                    title={search.trim() ? t`No titles match "${search}"` : t`No titles under ${filterLabel}`}
                    actionLabel={t`Clear filters`}
                    onAction={clearFilters}
                  />
                )
              }
            >
              <Stack gap={0}>
                {visible.map((row) => (
                  <SignalRow
                    key={row.id} row={row} busy={pending.has(row.id)}
                    onClear={clear} onExclude={setExcluded} onHide={(target) => clear(target, 'hide')}
                  />
                ))}
              </Stack>
            </ListState>

            <ModalFooter status={titlesPhase === 'ready' && <Trans>Showing {shown} of {total}</Trans>}>
              {(titlesPhase === 'ready' || titlesPhase === 'empty') && states?.nextCursor && (
                <Button variant="default" onClick={() => setCursor(states.nextCursor!)}>
                  <Trans>Load more</Trans>
                </Button>
              )}
              <Button variant="default" onClick={onClose}><Trans>Close</Trans></Button>
            </ModalFooter>
          </Stack>
        </Tabs.Panel>

        {lab?.capabilities.animeSignals && (
          <Tabs.Panel value="anime">
            <AnimeSignalsPanel onClose={onClose} />
          </Tabs.Panel>
        )}
      </Tabs>
    </Modal>
  )
}

/**
 * The full anime-signal list: search, role filter and every matching entry, unbounded. The Taste
 * tab's panel only shows the dial and a summary; this is where a reader checks one specific title.
 */
function AnimeSignalsPanel({ onClose }: { onClose: () => void }) {
  const { t } = useLingui()
  const queryClient = useQueryClient()
  const signalsQuery = useAnimeSignals()
  const { data } = signalsQuery
  const sync = useSyncAnimeSignals()
  const [syncError, setSyncError] = useState('')
  const [search, setSearch] = useState('')
  const [roleFilter, setRoleFilter] = useState<RoleFilter>('all')
  const [wasSyncing, setWasSyncing] = useState(false)

  const roles = useAnimeRoleFilters(data?.counts)

  // The Taste tab shows counts that come from the same pass this panel triggers, so when a sync
  // finishes here its numbers have to refresh there too rather than waiting for something else to
  // invalidate them.
  useEffect(() => {
    if (!data) return
    if (wasSyncing && !data.syncing) {
      void queryClient.invalidateQueries({ queryKey: ['feedback-lab'] })
    }
    setWasSyncing(data.syncing)
  }, [data, wasSyncing, queryClient])

  const entryTitles = useMemo(
    () => titleIndex(data?.entries ?? [], (entry) => [entry.title, entry.mangaTitle]),
    [data?.entries],
  )
  const filtered = useMemo(() => {
    const inRole = (data?.entries ?? []).filter((entry) => roleFilter === 'all' || entry.role === roleFilter)
    return fuzzyFilter(inRole, search, entryTitles)
  }, [data?.entries, entryTitles, search, roleFilter])
  const shown = filtered.length
  const total = data?.entries.length ?? 0

  async function runSync() {
    setSyncError('')
    try {
      await sync.mutateAsync()
    } catch (cause) {
      setSyncError(errorText(cause))
    }
  }

  const closeOnly = (
    <ModalFooter>
      <Button variant="default" onClick={onClose}><Trans>Close</Trans></Button>
    </ModalFooter>
  )

  if (!data) {
    return (
      <Stack gap="sm">
        <ListState
          query={signalsQuery}
          skeleton={
            <Stack gap="sm">
              <Skeleton h={14} w={260} maw="100%" radius="sm" />
              <Skeleton h={36} radius="sm" />
              <SkeletonRows rows={5} height={44} gap={18} />
            </Stack>
          }
          errorTitle={t`Couldn't load anime signals`}
          empty={null}
        >
          {null}
        </ListState>
        {closeOnly}
      </Stack>
    )
  }

  const noTracker = data.services.length === 0
  if (!data.enabled || noTracker) {
    return (
      <Stack gap="sm">
        <EmptyState
          compact
          mood="asking"
          title={noTracker
            ? t`Connect an AniList or MyAnimeList tracker to use this.`
            : t`Turn on anime signals on the Taste tab to use this.`}
        />
        {closeOnly}
      </Stack>
    )
  }

  return (
    <Stack gap="sm">
      <Group justify="space-between" align="center" wrap="wrap">
        <Text size="xs" c="var(--ink-3)">
          <AnimeSignalsStatusLine data={data} />
        </Text>
        <Button
          size="xs" variant="default" loading={sync.isPending} disabled={data.syncing}
          onClick={() => void runSync()}
        >
          <Trans>Sync now</Trans>
        </Button>
      </Group>

      {syncError && <Callout tone="danger" role="alert">{syncError}</Callout>}

      <SearchInput
        value={search} onChange={(event) => setSearch(event.currentTarget.value)} onClear={() => setSearch('')}
        placeholder={t`Search shows`}
        aria-label={t`Search shows`}
      />

      <SegmentFilters value={roleFilter} onChange={(value) => setRoleFilter(value as RoleFilter)} items={roles} />

      {filtered.length === 0 && (
        total === 0 ? (
          <EmptyState compact framed mood="asleep" title={t`No shows yet`} />
        ) : (
          <EmptyState
            compact
            framed
            mood="asking"
            title={search.trim() ? t`No shows match "${search}"` : t`No shows in this role`}
            actionLabel={t`Clear filters`}
            onAction={() => {
              setSearch('')
              setRoleFilter('all')
            }}
          />
        )
      )}

      <div style={{ overflowX: 'hidden' }}>
        <div className="signals-list">
          {filtered.map((entry) => (
            <AnimeSignalRow key={entry.key} entry={entry} />
          ))}
        </div>
      </div>

      <ModalFooter status={shown > 0 && <Trans>Showing {shown} of {total}</Trans>}>
        <Button variant="default" onClick={onClose}><Trans>Close</Trans></Button>
      </ModalFooter>
    </Stack>
  )
}

type ClearAction = 'clear-suppression' | 'clear-exposure' | 'clear-sentiment'

/** One row of filter chips with their counts. A filter with nothing in it stays away until it is the one on. */
function SegmentFilters({ value, onChange, items, pending }: {
  value: string
  onChange: (value: string) => void
  items: { value: string; label: string; count: number }[]
  /** Counts stay blank until the list has loaded. */
  pending?: boolean
}) {
  const shown = items.filter((item) => pending || item.count > 0 || item.value === 'all' || item.value === value)
  return (
    <TagChips>
      {shown.map((item) => (
        <TagChip
          key={item.value}
          active={value === item.value}
          count={pending ? undefined : item.count}
          onClick={() => onChange(item.value)}
        >
          {item.label}
        </TagChip>
      ))}
    </TagChips>
  )
}

function SignalRow({ row, busy, onClear, onExclude, onHide }: {
  row: Row
  busy: boolean
  onClear: (row: Row, action: ClearAction) => void
  onExclude: (row: Row, ignoreAsSeed: boolean) => void
  onHide: (row: Row) => void
}) {
  const { t } = useLingui()
  const label = useLabel()
  const state = row.state
  const sentiment = state?.sentiment ?? 'none'
  const suppression = state?.suppression ?? 'none'
  const exposure = state?.exposure ?? []
  const rating = row.rating
  const { format: formatRating } = useRatingFormat()
  const media = exposure.map((value) => label(EXPOSURE_LABELS[value] ?? value)).join(', ')
  const until = state?.dismissedUntilUtc ? formatRecentDate(state.dismissedUntilUtc) : ''
  const dismissalEnded = state?.dismissedUntilUtc != null && new Date(state.dismissedUntilUtc).getTime() <= Date.now()
  const id = row.id
  const title = row.title || t`Catalogue title ${id}`

  // A rating of 4 or under is the same statement as a thumbs down, so it gets the same line. The
  // ceiling lives in RecommendationFeedbackPolicy.AvoidRatingCeiling; 5 is neutral.
  const keptOut = sentiment === 'disliked' || (rating !== null && rating <= 4)

  const why = row.excluded
    ? t`On your shelf, not used for ranking`
    : keptOut
      ? t`Pushes down titles close to this one`
      : suppression !== 'none'
        ? t`Hidden from recommendations`
        : exposure.length > 0
          ? t`Not recommended again`
          : t`Shapes recommendations`

  const quiet = 'var(--ink-2)'
  const statuses: SignalStatusInfo[] = []
  if (row.excluded) statuses.push({ icon: IconBan, label: t`Excluded from taste`, color: quiet })
  if (sentiment === 'liked') statuses.push({ icon: IconThumbUp, label: t`Liked`, color: 'var(--ok)' })
  if (sentiment === 'disliked') statuses.push({ icon: IconThumbDown, label: t`Disliked`, color: 'var(--danger)' })
  if (row.rating !== null) {
    const rating = formatRating(row.rating)
    statuses.push({ icon: IconStarFilled, label: t`Rated ${rating}`, color: quiet, iconColor: 'var(--rating)' })
  }
  if (suppression === 'hidden') statuses.push({ icon: IconEyeOff, label: t`Hidden`, color: quiet })
  if (suppression === 'dismissed') {
    statuses.push({
      icon: IconClockPause,
      label: dismissalEnded ? t`Back in recommendations since ${until}` : t`Dismissed until ${until}`,
      color: quiet,
    })
  }
  if (exposure.length > 0) statuses.push({ icon: IconEyeCheck, label: t`Seen: ${media}`, color: 'var(--info)' })
  if (statuses.length === 0 && row.isRead) statuses.push({ icon: IconBook, label: t`Read`, color: 'var(--brand-fg)' })
  if (statuses.length === 0 && row.onShelf) statuses.push({ icon: IconBooks, label: t`On shelf`, color: 'var(--brand-fg)' })

  const actions: { label: string; icon: Icon; run: () => void }[] = []
  if (sentiment === 'liked') actions.push({ label: t`Clear the thumbs up`, icon: IconX, run: () => onClear(row, 'clear-sentiment') })
  if (sentiment === 'disliked') actions.push({ label: t`Clear the thumbs down`, icon: IconX, run: () => onClear(row, 'clear-sentiment') })
  if (suppression !== 'none') actions.push({ label: t`Restore this title`, icon: IconRestore, run: () => onClear(row, 'clear-suppression') })
  if (exposure.length > 0) actions.push({ label: t`Clear read or seen`, icon: IconRestore, run: () => onClear(row, 'clear-exposure') })
  if (row.onShelf) {
    actions.push(row.excluded
      ? { label: t`Use this title for taste`, icon: IconCompass, run: () => onExclude(row, false) }
      : { label: t`Exclude from taste`, icon: IconBan, run: () => onExclude(row, true) })
  } else if (suppression === 'none') {
    actions.push({ label: t`Hide`, icon: IconEyeOff, run: () => onHide(row) })
  }

  return (
    <div className="signals-row signals-row-title">
      <Thumb src={row.coverUrl} />
      <div className="signals-row-main">
        <Text size="sm" fw={600} c="var(--ink-hi)" truncate>{title}</Text>
        {row.genres.length > 0 && (
          <Text size="sm" c="var(--ink-3)" truncate>{row.genres.join(', ')}</Text>
        )}
      </div>
      <div className="signals-col signals-col-state">
        <div className="signals-statuses">
          {statuses.map((status) => <SignalStatus key={status.label} {...status} />)}
        </div>
        <Text size="sm" c="var(--ink-3)">{why}</Text>
      </div>
      <div className="signals-col signals-col-menu">
        {actions.length > 0 && (
          <Menu position="bottom-end" width={240} withinPortal sheetTitle={title}>
            <Menu.Target>
              <OverflowButton loading={busy} aria-label={t`Actions for ${title}`} />
            </Menu.Target>
            <Menu.Dropdown>
              {actions.map((action) => {
                const ActionGlyph = action.icon
                return (
                  <Menu.Item key={action.label} leftSection={<ActionGlyph size={16} />} onClick={action.run}>
                    {action.label}
                  </Menu.Item>
                )
              })}
            </Menu.Dropdown>
          </Menu>
        )}
      </div>
    </div>
  )
}
