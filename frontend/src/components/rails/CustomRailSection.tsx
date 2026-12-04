import { Suspense, useEffect, useMemo, useRef, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import {
  Button,
  Group,
  Menu,
  Modal,
  SimpleGrid,
  Skeleton,
  Text,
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
import { ModalHeading } from '../ui/ModalShell'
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
import { Rail } from '../ui/Rail'
import { SectionHeader } from '../ui/SectionHeader'
import { DensityMenu, LIBRARY_POSTER_COLS_BY_DENSITY, useDensityPref } from '../ui/viewPrefs'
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
 *   "Show more" goes to Discover and opens it there.
 */
export function CustomRailSection({
  rail,
  limit,
  onOpen,
  onShowMoreCatalogue,
}: {
  rail: CustomRail
  limit: number
  onOpen: OpenItem
  onShowMoreCatalogue?: (rail: DiscoverRail) => void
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

  const { data, isLoading, isError, refetch } = useCustomRailItems(rail.id, limit, seen)
  const [editing, setEditing] = useState<{ rail?: CustomRail; draft?: CustomRailDraft } | null>(null)
  const [confirmDelete, setConfirmDelete] = useState(false)
  const [libraryOpen, setLibraryOpen] = useState(false)

  const source = rail.spec.source
  const count = source === 'library' ? data?.seriesIds.length : data?.items.length
  const empty = data != null && !data.unavailable && count === 0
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
            {!empty && !isError && !data?.unavailable && (
              <Button variant="subtle" size="xs" onClick={showMore}>
                <Trans>Show more</Trans>
              </Button>
            )}
            <Menu position="bottom-end" withinPortal shadow="md">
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
        <Text c="var(--ink-3)" size="sm">
          <Trans>The saved Library filter this rail showed was deleted. Edit the rail to pick another.</Trans>
        </Text>
      ) : data?.unavailable ? (
        <Text c="var(--ink-3)" size="sm">
          <Trans>This rail needs the local MangaBaka database, which is switched off or still downloading.</Trans>
        </Text>
      ) : isError ? (
        <EmptyState
          compact
          title={t`Couldn't load this rail`}
          actionLabel={t`Retry`}
          onAction={() => void refetch()}
        />
      ) : empty ? (
        <Text c="var(--ink-3)" size="sm">
          <Trans>Nothing matches this rail right now.</Trans>
        </Text>
      ) : !data || isLoading ? (
        <RailPlaceholder engine={source === 'recommendations'} />
      ) : source === 'library' ? (
        <LibraryRailRow ids={data.seriesIds} />
      ) : source === 'recommendations' ? (
        <EngineRailRow items={data.items} seriesIdFor={seriesIdFor} onOpen={onOpen} savedFrom={savedFrom} />
      ) : (
        <DiscoverRailRow items={data.items} seriesIdFor={seriesIdFor} onOpen={onOpen} savedFrom={savedFrom} />
      )}

      {editing && (
        <Suspense fallback={null}>
          <LazyCustomRailEditor {...editing} onClose={() => setEditing(null)} />
        </Suspense>
      )}
      {libraryOpen && <LibraryRailModal rail={rail} onClose={() => setLibraryOpen(false)} />}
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

function RailPlaceholder({ engine }: { engine: boolean }) {
  return (
    <div className="discover-rail" data-engine={engine || undefined} aria-hidden>
      {Array.from({ length: 8 }, (_, i) => (
        <div key={i} className="discover-rail-item">
          <Skeleton radius="var(--radius-cover)" style={{ aspectRatio: '2 / 3' }} />
        </div>
      ))}
    </div>
  )
}

function useSeriesById() {
  const { data: series } = useSeries()
  return useMemo(() => new Map(activeSeries(series ?? []).map((s) => [s.id, s])), [series])
}

const noop = () => {}

/** A library rail's series, drawn with the library grid's own card. */
function LibraryRailRow({ ids }: { ids: number[] }) {
  const byId = useSeriesById()
  const readTracking = useReadTracking()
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
function LibraryRailModal({ rail, onClose }: { rail: CustomRail; onClose: () => void }) {
  const { t } = useLingui()
  const { data, isLoading, isError, refetch } = useCustomRailItems(rail.id, 500)
  const byId = useSeriesById()
  const readTracking = useReadTracking()
  const { density, setDensity } = useDensityPref('custom-rail-expand')
  const cols = LIBRARY_POSTER_COLS_BY_DENSITY[density]
  const series = (data?.seriesIds ?? []).map((id) => byId.get(id)).filter((s): s is SeriesDto => s != null)
  const count = series.length
  return (
    <Modal opened onClose={onClose} fullScreen title={<ModalHeading title={rail.name} />}>
      {isError ? (
        <EmptyState
          title={t`Couldn't load this rail`}
          actionLabel={t`Retry`}
          onAction={() => void refetch()}
        />
      ) : !data || isLoading ? (
        <SimpleGrid cols={cols} spacing="md">
          {Array.from({ length: 12 }, (_, i) => (
            <Skeleton key={i} radius="var(--radius-cover)" style={{ aspectRatio: '2 / 3' }} />
          ))}
        </SimpleGrid>
      ) : (
        <>
          <Group justify="space-between" mb="sm">
            <Text c="var(--ink-3)" size="sm">
              <Plural value={count} one="# series" other="# series" />
            </Text>
            <DensityMenu value={density} onChange={setDensity} />
          </Group>
          <SimpleGrid cols={cols} spacing="md">
            {series.map((s) => (
              <CoverCard key={s.id} series={s} selectMode={false} selected={false} readTracking={readTracking} onToggle={noop} />
            ))}
          </SimpleGrid>
        </>
      )}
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
