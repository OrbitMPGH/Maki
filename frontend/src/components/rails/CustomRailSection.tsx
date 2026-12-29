import { Suspense, useEffect, useMemo, useRef, useState } from 'react'
import { LazyOverlay } from '../LazyOverlay'
import { useNavigate } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import {
  Button,
  Group,
  SimpleGrid,
  Skeleton,
} from '@mantine/core'
import {
  IconCopy,
  IconFilter,
  IconLibrary,
  IconPencil,
  IconPlus,
  IconCompass,
  IconTrash,
} from '../../lib/icons'
import { OverflowButton } from '../ui/OverflowButton'
import { Menu } from '../ui/Menu'
import { Modal } from '../ui/Modal'
import { ModalFooter, ModalHeading } from '../ui/ModalShell'
import { Note } from '../ui/Note'
import { MODAL_SIZE } from '../ui/modalSizes'
import {
  useSeries,
  useSeriesIdLookup,
  type DiscoverRail,
  type RecommendationApplyState,
} from '../../api/hooks'
import {
  customRailAsDiscoverRail,
  useCustomRailItems,
  type CustomRail,
  type CustomRailPlacement,
} from '../../api/customRails'
import { useReadTracking } from '../../api/reader'
import type { SeriesDto } from '../../api/types'
import { filtersFromSpec } from '../CatalogueFilters'
import { activeSeries } from '../../lib/series'
import { CoverCard } from '../ui/CoverCard'
import { DiscoverRailRow, EngineRailRow, type OpenItem } from '../ui/DiscoverRail'
import type { ShortlistSource } from '../../api/shortlist'
import { EmptyState } from '../ui/EmptyState'
import { ListError, listState } from '../ui/ListState'
import { Rail } from '../ui/Rail'
import { RailSkeleton } from '../ui/RailSkeleton'
import { SectionHeader } from '../ui/SectionHeader'
import { DensityMenu, POSTER_COLS_BY_DENSITY, useDensityPref } from '../ui/viewPrefs'
import { useRowItems } from '../discover/useRowItems'
import type { CustomRailDraft } from './CustomRailEditor'
import { retryableLazy } from '../../lib/retryableLazy'
import { ensureCatalogGroup } from '../../i18n'

const LazyCustomRailEditor = retryableLazy(() =>
  Promise.all([import('./CustomRailEditor'), ensureCatalogGroup('glossary').catch(() => {})]).then(([m]) => ({
    default: m.CustomRailEditor,
  })),
)
const LazyDeleteRailDialog = retryableLazy(() =>
  import('./DeleteRailDialog').then((m) => ({ default: m.DeleteRailDialog })),
)

const ICONS = { library: IconLibrary, recommendations: IconCompass, catalogue: IconFilter }

/**
 * One custom rail, fetched once it nears the viewport: every rail on a page is its own query, and a
 * recommendation rail can cost a full index scan when its pool is cold.
 *
 * @param onShowMoreCatalogue Discover's own expand view. Without it (on Home), a catalogue rail's
 *   "Show all" goes to Discover and opens it there.
 */
export function CustomRailSection({
  rail,
  limit,
  onOpen,
  onShowMoreCatalogue,
  skip,
  onItems,
}: {
  rail: CustomRail
  limit: number
  onOpen: OpenItem
  onShowMoreCatalogue?: (rail: DiscoverRail) => void
  /** Provider ids that stand elsewhere on the page and are left out here. A library rail keeps all. */
  skip?: ReadonlySet<string>
  /**
   * Hears the provider ids the rail holds, null until it has loaded, which it only does near the
   * screen. A library rail holds none.
   */
  onItems?: (ids: string[] | null) => void
}) {
  const { t } = useLingui()
  const navigate = useNavigate()
  const seriesIdFor = useSeriesIdLookup()
  const savedFrom = useMemo<ShortlistSource>(
    () => ({ savedFrom: `rail:${rail.id}`, savedFromDetail: rail.name }),
    [rail.id, rail.name],
  )
  // Observed only until the rail first nears the viewport; a live observer re-rendered the whole
  // rail each time it crossed the margin on the way past.
  const ref = useRef<HTMLDivElement>(null)
  const [seen, setSeen] = useState(false)
  useEffect(() => {
    const el = ref.current
    if (seen || !el) return
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((e) => e.isIntersecting)) setSeen(true)
      },
      { rootMargin: '600px' },
    )
    observer.observe(el)
    return () => observer.disconnect()
  }, [seen])

  const query = useCustomRailItems(rail.id, limit, seen)
  const { data, error, refetch } = query
  const [editing, setEditing] = useState<{ rail?: CustomRail; draft?: CustomRailDraft } | null>(null)
  const [confirmDelete, setConfirmDelete] = useState(false)
  const [libraryOpen, setLibraryOpen] = useState(false)

  const source = rail.spec.source
  const phase = listState(query, source === 'library' ? data?.seriesIds.length : data?.items.length)
  const items = useRowItems(data?.items, phase === 'pending', skip, onItems)
  const count = source === 'library' ? data?.seriesIds.length : items?.length
  const otherPlacement: CustomRailPlacement = rail.placement === 'home' ? 'discover' : 'home'
  const canDuplicateAcross = source !== 'library' || otherPlacement === 'home'

  const showMore = () => {
    if (source === 'recommendations') {
      navigate('/discover/recommended', {
        state: {
          recommendationFilters: filtersFromSpec(rail.spec.filters ?? {}),
          seeds: rail.spec.seeds ?? undefined,
          source: 'custom-rail',
          obscurity: rail.spec.obscurity ?? 0,
          diversity: rail.spec.diversity ?? 0,
        } satisfies RecommendationApplyState,
      })
    } else if (source === 'catalogue') {
      if (onShowMoreCatalogue) onShowMoreCatalogue(customRailAsDiscoverRail(rail, data?.items ?? []))
      else navigate('/discover', { state: { expandRailId: rail.id } })
    } else {
      setLibraryOpen(true)
    }
  }

  const railName = rail.name
  const duplicate = (placement: CustomRailPlacement) =>
    setEditing({ draft: { name: rail.name, placement, spec: rail.spec } })

  return (
    <div ref={ref}>
      <SectionHeader
        icon={ICONS[source]}
        title={rail.name}
        count={count || undefined}
        action={
          <Group gap={4} wrap="nowrap">
            {phase === 'ready' && !data?.unavailable && (
              <Button variant="subtle" size="xs" onClick={showMore}>
                <Trans>Show all</Trans>
              </Button>
            )}
            <Menu position="bottom-end" withinPortal sheetTitle={rail.name} shadow="md">
              <Menu.Target>
                <OverflowButton aria-label={t`Rail options`} />
              </Menu.Target>
              <Menu.Dropdown>
                <Menu.Item leftSection={<IconPencil size={16} />} onClick={() => setEditing({ rail })}>
                  <Trans>Edit</Trans>
                </Menu.Item>
                <Menu.Item leftSection={<IconCopy size={16} />} onClick={() => duplicate(rail.placement)}>
                  <Trans>Duplicate</Trans>
                </Menu.Item>
                {canDuplicateAcross && (
                  <Menu.Item leftSection={<IconCopy size={16} />} onClick={() => duplicate(otherPlacement)}>
                    {otherPlacement === 'home' ? <Trans>Copy to Home</Trans> : <Trans>Copy to Discover</Trans>}
                  </Menu.Item>
                )}
                <Menu.Divider />
                <Menu.Item
                  color="var(--danger)"
                  leftSection={<IconTrash size={16} />}
                  onClick={() => setConfirmDelete(true)}
                >
                  <Trans>Delete</Trans>
                </Menu.Item>
              </Menu.Dropdown>
            </Menu>
          </Group>
        }
        chevron
      />

      {data?.unavailable === 'filterDeleted' ? (
        <Note
          tone="warn"
          action={
            <Button size="xs" variant="default" onClick={() => setEditing({ rail })}>
              <Trans>Edit rail</Trans>
            </Button>
          }
        >
          <Trans>The saved Library filter this rail showed was deleted. Edit the rail to pick another.</Trans>
        </Note>
      ) : data?.unavailable ? (
        <Note tone="warn">
          <Trans>This rail needs the local MangaBaka database, which is switched off or still downloading.</Trans>
        </Note>
      ) : phase === 'pending' ? (
        <RailSkeleton flush engine={source === 'recommendations'} />
      ) : phase === 'offline' ? (
        <EmptyState compact framed title={t`Not available offline`} />
      ) : phase === 'error' ? (
        <ListError title={t`Couldn't load this rail`} error={error} onRetry={refetch} />
      ) : phase === 'empty' || !data ? (
        <EmptyState compact framed mood="asleep" title={t`Nothing matches this rail right now`} />
      ) : source === 'library' ? (
        <LibraryRailRow ids={data.seriesIds} />
      ) : source === 'recommendations' ? (
        <EngineRailRow items={items ?? data.items} seriesIdFor={seriesIdFor} onOpen={onOpen} savedFrom={savedFrom} />
      ) : (
        <DiscoverRailRow items={items ?? data.items} seriesIdFor={seriesIdFor} onOpen={onOpen} savedFrom={savedFrom} />
      )}

      {editing && (
        <Suspense fallback={null}>
          <LazyCustomRailEditor {...editing} onClose={() => setEditing(null)} />
        </Suspense>
      )}
      <LazyOverlay open={libraryOpen}>
        {(committed, onExited) => (
          <LibraryRailModal rail={rail} opened={committed && libraryOpen} onExited={onExited} onClose={() => setLibraryOpen(false)} />
        )}
      </LazyOverlay>
      {confirmDelete && (
        <Suspense fallback={null}>
          <LazyDeleteRailDialog
            opened
            onClose={() => setConfirmDelete(false)}
            railId={rail.id}
            railName={railName}
          />
        </Suspense>
      )}
    </div>
  )
}

/** Undefined until the library has loaded, so an id list never reads as empty before then. */
function useSeriesById() {
  const seriesQuery = useSeries()
  const series = seriesQuery.data
  const byId = useMemo(() => (series ? new Map(activeSeries(series).map((s) => [s.id, s])) : undefined), [series])
  return { byId, seriesQuery }
}

const noop = () => {}

/** A library rail's series, drawn with the library grid's own card. */
function LibraryRailRow({ ids }: { ids: number[] }) {
  const { t } = useLingui()
  const { byId, seriesQuery } = useSeriesById()
  const readTracking = useReadTracking()
  if (!byId) {
    const phase = listState(seriesQuery)
    if (phase === 'offline') return <EmptyState compact framed title={t`Not available offline`} />
    if (phase === 'error') {
      return <ListError title={t`Couldn't load your library`} error={seriesQuery.error} onRetry={seriesQuery.refetch} />
    }
    return <RailSkeleton flush />
  }
  const series = ids.map((id) => byId.get(id)).filter((s): s is SeriesDto => s != null)
  return (
    <Rail>
      {series.map((s) => (
        <div key={s.id} className="discover-rail-item">
          <CoverCard series={s} selectMode={false} selected={false} readTracking={readTracking} onToggle={noop} />
        </div>
      ))}
    </Rail>
  )
}

/** Every series a library rail matches, as a grid. */
function LibraryRailModal({
  rail,
  opened,
  onExited,
  onClose,
}: {
  rail: CustomRail
  opened: boolean
  onExited: () => void
  onClose: () => void
}) {
  const { t } = useLingui()
  const query = useCustomRailItems(rail.id, 500)
  const { data } = query
  const { byId, seriesQuery } = useSeriesById()
  const readTracking = useReadTracking()
  const { density, setDensity } = useDensityPref('custom-rail-expand')
  const cols = POSTER_COLS_BY_DENSITY[density]
  const series = byId ? (data?.seriesIds ?? []).map((id) => byId.get(id)).filter((s): s is SeriesDto => s != null) : []
  const count = series.length
  // The rail's ids and the library both have to land; whichever failed is the one Retry asks again.
  const failedQuery = query.isError && !data ? query : !byId && seriesQuery.isError ? seriesQuery : null
  const phase = failedQuery ? listState(failedQuery) : byId ? listState(query, count) : 'pending'
  return (
    <Modal opened={opened} onExitTransitionEnd={onExited} onClose={onClose} size={MODAL_SIZE.xwide} title={<ModalHeading title={rail.name} />}>
      {phase === 'offline' ? (
        <EmptyState compact title={t`Not available offline`} />
      ) : phase === 'error' ? (
        <ListError title={t`Couldn't load this rail`} error={failedQuery?.error} onRetry={failedQuery?.refetch} />
      ) : phase === 'pending' ? (
        <SimpleGrid cols={cols} spacing="md" aria-hidden>
          {Array.from({ length: 12 }, (_, i) => (
            <Skeleton key={i} radius="var(--radius-cover)" style={{ aspectRatio: '2 / 3' }} />
          ))}
        </SimpleGrid>
      ) : phase === 'empty' ? (
        <EmptyState compact mood="asleep" title={t`Nothing matches this rail right now`} />
      ) : (
        <>
          <Group justify="flex-end" mb="sm">
            <DensityMenu value={density} onChange={setDensity} />
          </Group>
          <SimpleGrid cols={cols} spacing="md">
            {series.map((s) => (
              <CoverCard key={s.id} series={s} selectMode={false} selected={false} readTracking={readTracking} onToggle={noop} />
            ))}
          </SimpleGrid>
        </>
      )}
      <ModalFooter status={phase === 'ready' && <Plural value={count} one="# series" other="# series" />}>
        <Button variant="default" onClick={onClose}>
          <Trans>Close</Trans>
        </Button>
      </ModalFooter>
    </Modal>
  )
}

/** Opens the editor for a new rail. */
export function AddRailButton({
  placement,
  label,
  onCreated,
}: {
  placement: CustomRailPlacement
  label?: React.ReactNode
  onCreated?: (rail: CustomRail) => void
}) {
  const [open, setOpen] = useState(false)
  const draft: CustomRailDraft = {
    placement,
    spec: { source: placement === 'home' ? 'library' : 'recommendations' },
  }
  return (
    <>
      <Button variant="subtle" color="var(--neutral)" leftSection={<IconPlus size={16} />} onClick={() => setOpen(true)}>
        {label ?? <Trans>Add a rail</Trans>}
      </Button>
      {open && (
        <Suspense fallback={null}>
          <LazyCustomRailEditor draft={draft} onSaved={onCreated} onClose={() => setOpen(false)} />
        </Suspense>
      )}
    </>
  )
}
