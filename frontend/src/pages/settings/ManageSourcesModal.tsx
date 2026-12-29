import { Menu } from '../../components/ui/Menu'
import { Modal } from '../../components/ui/Modal'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListError, SkeletonRows } from '../../components/ui/ListState'
import { SearchInput } from '../../components/ui/SearchInput'
import { useEffect, useMemo, useRef, useState, type DragEvent, type ReactNode } from 'react'
import { ActionIcon, Button, Group, Kbd, MultiSelect, Popover, Select, Stack, Switch, Tabs, Text, UnstyledButton } from '@mantine/core'
import { useHotkeys } from '@mantine/hooks'
import { notifications } from '../../lib/toast'
import { useQueryClient } from '@tanstack/react-query'
import {
  IconArrowUp,
  IconBook,
  IconChevronDown,
  IconChevronUp,
  IconDownload,
  IconFileImport,
  IconGripVertical,
  IconLanguage,
  IconPencil,
  IconPlus,
  IconPuzzle,
  
  IconShield,
  IconTool,
  IconTrash,
  IconUsers,
  IconWorldWww,
  IconPackages,
} from '../../lib/icons'
import { OverflowButton } from '../../components/ui/OverflowButton'
import { TabStage } from '../../components/ui/TabStage'
import { TagChip, TagChips } from '../../components/ui/TagChip'
import { FilterMenuButton, FilterMultiMenuButton } from '../../components/ListControls'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import {
  useSaveSourcePriority, useSourcePriority, useSourceProxy, useSources,
  type SourceContent, type SourceInfo, type SourceQualitySummary,
} from '../../api/hooks'
import { languageName } from '../../api/titles'
import { useRefreshSuwayomiSources, useSetSuwayomiSourceLanguage, useSuwayomiConnection } from '../../api/suwayomi'
import { SourceIcon, baseLanguage, sourceHost } from '../../sourceIcons'
import { ConfirmDialog } from '../../components/ui/ConfirmDialog'
import { DelayedLoader } from '../../components/ui/DelayedLoader'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { useAuth } from '../../auth/AuthProvider'
import { errorText } from '../../api/errorText'
import { fetchCustomSourceExport, useCustomSources, useDeleteCustomSource, type CustomSourceDefinition } from '../../api/customSources'
import { CustomSourceWizard, type WizardMode } from './CustomSourceWizard'
import { CustomRepositoriesPanel } from './CustomRepositoriesPanel'
import { COMMON_LANGUAGES, LANGUAGE_CODE, MIXED_LANGUAGE } from './sourceLanguages'
import { MetaList } from '../../components/ui/MetaList'
import { GlobalScanlationGroupsModal } from '../../components/ScanlationGroupsModal'
import { Callout } from '../../components/ui/Callout'
import { announce } from '../../lib/announce'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { useReorderFocus } from '../../lib/reorder'
import { Tooltip } from '../../components/ui/Tooltip'

type StateFilter = 'all' | 'on' | 'off'
export type ProviderFilter = 'builtin' | 'suwayomi' | 'custom'

/** One row in the catalogue: a source, or every language variant of one Suwayomi site. */
interface CatalogueEntry {
  key: string
  source: SourceInfo
  /** Set for a site whose extension registers one Suwayomi source per language. */
  members?: SourceInfo[]
}

/**
 * Which site a Suwayomi source is a language variant of. A mixed-language source stays on its own
 * row: it is one source with a chapter language to set, not one of several to pick from.
 */
const siteKeyOf = (source: SourceInfo) =>
  source.suwayomi && !source.suwayomi.mixedLanguage ? source.suwayomi.siteName.toLowerCase() : null

/** What the search box matches a source's site on. A Suwayomi source's base URL is the Suwayomi server. */
const hostOf = (source: SourceInfo) => (source.provider === 'suwayomi' ? 'suwayomi' : sourceHost(source.baseUrl))

type Pane = 'catalogue' | 'priority'

const CONTENT_ORDER: SourceContent[] = ['manga', 'manhwa', 'manhua', 'webtoon', 'doujinshi']

/** Language names in the reader's UI language, falling back to the English table in `titles.ts`. */
function useLanguageNamer() {
  const { i18n } = useLingui()
  return useMemo(() => {
    let names: Intl.DisplayNames | null = null
    try {
      names = new Intl.DisplayNames([i18n.locale], { type: 'language' })
    } catch {
      names = null
    }
    return (code: string) => {
      try {
        return names?.of(code) ?? languageName(code) ?? code
      } catch {
        return languageName(code) ?? code
      }
    }
  }, [i18n.locale])
}

function useContentLabels(): Record<SourceContent, string> {
  const { t } = useLingui()
  return {
    manga: t`Manga`,
    manhwa: t`Manhwa`,
    manhua: t`Manhua`,
    webtoon: t`Webtoon`,
    doujinshi: t`Doujinshi`,
  }
}

function QualityTag({ quality }: { quality: SourceQualitySummary }) {
  const { t, i18n } = useLingui()
  const bpp = i18n.number(quality.bitsPerPixel, { maximumFractionDigits: 2 })
  const samples = quality.samples
  const series = quality.series
  const label = {
    high: t`High quality`,
    good: t`Good quality`,
    fair: t`Fair quality`,
    low: t`Low quality`,
  }[quality.rating]
  const basis =
    quality.basis === 'library'
      ? plural(samples, {
          one: `Measured from # chapter across ${series} series in your library: ${bpp} bits per pixel, JPG equivalent.`,
          other: `Measured from # chapters across ${series} series in your library: ${bpp} bits per pixel, JPG equivalent.`,
        })
      : t`Measured on a sample library, not yet on yours: ${bpp} bits per pixel, JPG equivalent. Sharper, less compressed pages score higher.`
  return (
    <Tooltip label={basis} events={{ hover: true, focus: true, touch: true }} maw={280}>
      <span className="source-tag" data-tone={`quality-${quality.rating}`} tabIndex={0}>
        {label}
      </span>
    </Tooltip>
  )
}

function SourceTags({ source, contentLabels, nameOfLanguage, proxied = false }: {
  source: SourceInfo
  contentLabels: Record<SourceContent, string>
  nameOfLanguage: (code: string) => string
  /** Goes through the source proxy; only admins are told. */
  proxied?: boolean
}) {
  const languages = source.supportedLanguages ?? []
  const languageCount = new Set(languages.map(baseLanguage)).size
  return (
    <div className="source-tags">
      {source.suwayomi?.missing && (
        <span className="source-tag" data-tone="broken"><Trans>No longer in Suwayomi</Trans></span>
      )}
      {source.suwayomi?.needsSetup && (
        <span className="source-tag" data-tone="setup"><Trans>Several languages, pick one</Trans></span>
      )}
      {source.custom?.invalid && (
        <Tooltip label={source.custom.problem} disabled={!source.custom.problem} events={{ hover: true, focus: true, touch: true }} maw={320}>
          <span className="source-tag" data-tone="broken" tabIndex={0}><Trans>Not working</Trans></span>
        </Tooltip>
      )}
      {source.custom && !source.custom.invalid && source.custom.failing && (
        <Tooltip
          label={<Trans>The last check could not list the sample series. The site's layout may have changed. Edit the definition to check.</Trans>}
          events={{ hover: true, focus: true, touch: true }}
          maw={320}
        >
          <span className="source-tag" data-tone="broken" tabIndex={0}><Trans>Not working</Trans></span>
        </Tooltip>
      )}
      {source.custom && !source.custom.invalid && !source.custom.hasSearch && (
        <Tooltip
          label={<Trans>This site has no search, so Maki never finds series on it by itself. Link each series by pasting its URL.</Trans>}
          events={{ hover: true, focus: true, touch: true }}
          maw={280}
        >
          <span className="source-tag" data-tone="setup" tabIndex={0}><Trans>Link by URL</Trans></span>
        </Tooltip>
      )}
      {source.custom?.origin && (
        <Tooltip
          label={source.custom.origin.repository}
          disabled={!source.custom.origin.repository}
          events={{ hover: true, focus: true, touch: true }}
        >
          <span className="source-tag" data-tone="kind" tabIndex={0}>
            {source.custom.origin.repositoryName
              ?? (source.custom.origin.repository ? sourceHost(source.custom.origin.repository) : null)}
          </span>
        </Tooltip>
      )}
      {source.custom?.origin?.updateAvailable && (
        <span className="source-tag" data-tone="setup"><Trans>Update available</Trans></span>
      )}
      {source.custom?.detached && (
        <Tooltip
          label={<Trans>Edited here after it was installed, so updates from its repository no longer apply.</Trans>}
          events={{ hover: true, focus: true, touch: true }}
          maw={280}
        >
          <span className="source-tag" data-tone="kind" tabIndex={0}><Trans>Edited locally</Trans></span>
        </Tooltip>
      )}
      {source.kind === 'official' && <span className="source-tag" data-tone="official"><Trans>Official</Trans></span>}
      {source.kind === 'scanlator' && <span className="source-tag" data-tone="scanlator"><Trans>Scanlator</Trans></span>}
      {source.kind === 'aggregator' && <span className="source-tag" data-tone="aggregator"><Trans>Aggregator</Trans></span>}
      {(source.content ?? []).map((c) => contentLabels[c] && (
        <span key={c} className="source-tag">{contentLabels[c]}</span>
      ))}
      {source.quality && <QualityTag quality={source.quality} />}
      {source.rating === 'adult' && <span className="source-tag" data-tone="adult"><Trans>18+</Trans></span>}
      {source.rating === 'mature' && <span className="source-tag" data-tone="mature"><Trans>Mature</Trans></span>}
      {languageCount > 3 ? (
        <Tooltip
          label={[...new Set(languages.map(nameOfLanguage))].sort((a, b) => a.localeCompare(b)).join(', ')}
          events={{ hover: true, focus: true, touch: true }}
          maw={280}
        >
          <span className="source-tag" data-tone="languages" tabIndex={0}>
            <Plural value={languageCount} one="# language" other="# languages" />
          </span>
        </Tooltip>
      ) : (
        languages.map((code) => (
          <Tooltip key={code} label={nameOfLanguage(code)} events={{ hover: true, focus: true, touch: true }}>
            <span className="source-tag" data-tone="language" tabIndex={0}>{code}</span>
          </Tooltip>
        ))
      )}
      {source.needsFlareSolverr && (
        <span className="source-tag" data-tone="flare">
          <IconShield size={11} />
          <Trans>FlareSolverr</Trans>
        </span>
      )}
      {source.needsLogin && (
        <span className="source-tag" data-tone="kind"><Trans>Login</Trans></span>
      )}
      {source.supportsLanguageFilter && (
        <span className="source-tag" data-tone="filter"><Trans>Language filter</Trans></span>
      )}
      {proxied && (
        <span className="source-tag" data-tone="kind"><Trans>Proxy</Trans></span>
      )}
    </div>
  )
}

/**
 * The enabled sources in rank order, reordered by dragging or the arrow buttons. Dragging follows
 * PriorityList: rows only shift visually while the pointer moves and the order commits on drop,
 * because reordering the DOM mid-drag slides rows past a still cursor and re-triggers.
 */
function PriorityRail({ items, onChange, labelOf }: {
  items: string[]
  onChange: (order: string[]) => void
  labelOf: (name: string) => string
}) {
  const { t } = useLingui()
  const moveButton = useReorderFocus()
  const [dragFrom, setDragFrom] = useState<number | null>(null)
  const [hover, setHover] = useState<number | null>(null)
  const [rowHeight, setRowHeight] = useState(0)
  const listRef = useRef<HTMLDivElement>(null)

  function handleDragOver(e: DragEvent) {
    e.preventDefault()
    e.dataTransfer.dropEffect = 'move'
    if (dragFrom === null || !listRef.current || rowHeight === 0) return
    const rect = listRef.current.getBoundingClientRect()
    const index = Math.floor((e.clientY - rect.top) / rowHeight)
    setHover(Math.min(Math.max(index, 0), items.length - 1))
  }

  function commit(e: DragEvent) {
    if (e.dataTransfer.dropEffect !== 'none' && dragFrom !== null && hover !== null && dragFrom !== hover) {
      const next = [...items]
      const [moved] = next.splice(dragFrom, 1)
      next.splice(hover, 0, moved)
      onChange(next)
    }
    setDragFrom(null)
    setHover(null)
  }

  function move(index: number, by: number, label: string) {
    const to = index + by
    if (to < 0 || to >= items.length) return
    const next = [...items]
    ;[next[index], next[to]] = [next[to], next[index]]
    onChange(next)
    const position = to + 1
    const total = next.length
    announce(t`${label} moved to position ${position} of ${total}`)
  }

  if (items.length === 0) {
    return (
      <div className="source-manager-empty">
        <EmptyState compact mood="asleep" title={t`Nothing enabled`} />
      </div>
    )
  }

  return (
    <div ref={listRef} onDragOver={handleDragOver} onDrop={(e) => e.preventDefault()}>
      {items.map((name, i) => {
        let shift = 0
        if (dragFrom !== null && hover !== null && i !== dragFrom) {
          if (dragFrom < hover && i > dragFrom && i <= hover) shift = -1
          else if (dragFrom > hover && i >= hover && i < dragFrom) shift = 1
        }
        const label = labelOf(name)
        return (
          <div
            key={name}
            className="source-rail-row"
            draggable
            data-dragging={dragFrom === i || undefined}
            onDragStart={(e) => {
              const original = e.currentTarget
              const clone = original.cloneNode(true) as HTMLElement
              clone.style.position = 'fixed'
              clone.style.top = '-9999px'
              clone.style.left = '-9999px'
              clone.style.width = `${original.offsetWidth}px`
              document.body.appendChild(clone)
              e.dataTransfer.effectAllowed = 'move'
              e.dataTransfer.setDragImage(clone, e.nativeEvent.offsetX, e.nativeEvent.offsetY)
              setTimeout(() => document.body.removeChild(clone), 0)
              setDragFrom(i)
              setHover(i)
              setRowHeight(original.getBoundingClientRect().height)
            }}
            onDragEnd={commit}
            style={{
              transform: shift ? `translateY(${shift * rowHeight}px)` : undefined,
              pointerEvents: dragFrom !== null && i !== dragFrom ? 'none' : undefined,
            }}
          >
            <IconGripVertical size={16} className="source-rail-grip" />
            <span className="source-rail-rank">{i + 1}</span>
            <SourceIcon name={name} label={label} size={28} />
            <span className="source-rail-name">{label}</span>
            <span className="source-rail-moves">
              <ActionIcon
                variant="subtle" color="var(--neutral)" size="sm"
                aria-label={t`Move ${label} up`}
                {...moveButton(`${name}:up`, i === 0, () => move(i, -1, label))}
              >
                <IconChevronUp size={16} />
              </ActionIcon>
              <ActionIcon
                variant="subtle" color="var(--neutral)" size="sm"
                aria-label={t`Move ${label} down`}
                {...moveButton(`${name}:down`, i === items.length - 1, () => move(i, 1, label))}
              >
                <IconChevronDown size={16} />
              </ActionIcon>
            </span>
          </div>
        )
      })}
    </div>
  )
}

/**
 * The chapter language of a Suwayomi source that mixes languages. Mihon chapters carry no language,
 * so every chapter from it is filed under this one, and the source stays off until one is picked.
 */
function SuwayomiLanguageSetup({ source, options, opened, onToggle, onSaved }: {
  source: SourceInfo
  options: { value: string; label: string }[]
  opened: boolean
  onToggle: (open: boolean) => void
  onSaved: () => void
}) {
  const { t } = useLingui()
  const save = useSetSuwayomiSourceLanguage()
  const current = source.suwayomi?.chapterLanguage ?? null
  const needsSetup = source.suwayomi?.needsSetup ?? false
  const [value, setValue] = useState<string | null>(current)
  const label = source.displayName

  useEffect(() => {
    if (opened) setValue(current)
  }, [opened, current])

  return (
    <Popover opened={opened} onChange={onToggle} position="bottom-end" width={300} shadow="md" withArrow trapFocus>
      <Popover.Target>
        {needsSetup ? (
          <Button
            size="compact-xs"
            variant="light"
            leftSection={<IconLanguage size={13} />}
            onClick={() => onToggle(!opened)}
            aria-expanded={opened}
          >
            <Trans>Set up</Trans>
          </Button>
        ) : (
          <ActionIcon
            variant="subtle"
            color="var(--neutral)"
            size="sm"
            onClick={() => onToggle(!opened)}
            aria-expanded={opened}
            aria-label={t`Change the chapter language of ${label}`}
          >
            <IconLanguage size={16} />
          </ActionIcon>
        )}
      </Popover.Target>
      <Popover.Dropdown>
        <Stack gap="xs">
          <Text size="sm" fw={600} c="var(--ink-hi)"><Trans>Chapter language</Trans></Text>
          <Text size="xs" c="var(--ink-3)">
            <Trans>{label} mixes languages. Every chapter from it is filed under the one you pick.</Trans>
          </Text>
          <Select
            data={options}
            value={value}
            onChange={setValue}
            searchable
            openOnFocus={false}
            selectFirstOptionOnChange
            placeholder={t`Pick a language`}
            aria-label={t`Chapter language for ${label}`}
            nothingFoundMessage={t`No language matches`}
            maxDropdownHeight={220}
            comboboxProps={{ withinPortal: false }}
          />
          <Group justify="flex-end" gap="xs">
            <Button size="xs" variant="default" onClick={() => onToggle(false)}>
              <Trans>Cancel</Trans>
            </Button>
            <Button
              size="xs"
              disabled={!value || value === current}
              loading={save.isPending}
              onClick={() => {
                if (!value || !source.suwayomi) return
                save.mutate({ id: source.suwayomi.sourceId, chapterLanguage: value }, {
                  onSuccess: () => {
                    onToggle(false)
                    if (needsSetup) onSaved()
                  },
                })
              }}
            >
              <Trans>Save</Trans>
            </Button>
          </Group>
        </Stack>
      </Popover.Dropdown>
    </Popover>
  )
}

/**
 * The languages of a Suwayomi site whose extension registers one source per language, as MangaDex
 * does. Each pick is still its own source underneath, with its own chapters and its own place on the
 * priority rail; this only spares the catalogue forty rows of the same site.
 */
function SuwayomiLanguagePicker({ siteName, members, selected, onChange, opened, onToggle, nameOfLanguage }: {
  siteName: string
  members: SourceInfo[]
  selected: string[]
  onChange: (names: string[]) => void
  opened: boolean
  onToggle: (open: boolean) => void
  nameOfLanguage: (code: string) => string
}) {
  const { t } = useLingui()
  const gone = t`no longer in Suwayomi`
  const options = members
    .map((member) => {
      const code = member.suwayomi?.lang ?? member.supportedLanguages?.[0] ?? member.name
      const label = `${nameOfLanguage(code)} (${code})`
      return { value: member.name, label: member.suwayomi?.missing ? `${label}, ${gone}` : label }
    })
    .sort((a, b) => a.label.localeCompare(b.label))

  return (
    <Popover opened={opened} onChange={onToggle} position="bottom-end" width={320} shadow="md" withArrow trapFocus>
      <Popover.Target>
        <Button
          size="compact-xs"
          variant="light"
          leftSection={<IconLanguage size={13} />}
          onClick={() => onToggle(!opened)}
          aria-expanded={opened}
        >
          <Trans>Languages</Trans>
        </Button>
      </Popover.Target>
      <Popover.Dropdown>
        <Stack gap="xs">
          <Text size="sm" fw={600} c="var(--ink-hi)"><Trans>{siteName} languages</Trans></Text>
          <Text size="xs" c="var(--ink-3)">
            <Trans>Each language you pick is searched separately.</Trans>
          </Text>
          <MultiSelect
            data={options}
            value={selected}
            onChange={onChange}
            searchable
            clearable
            openOnFocus={false}
            selectFirstOptionOnChange
            hidePickedOptions
            placeholder={selected.length === 0 ? t`Pick languages` : undefined}
            aria-label={t`Languages of ${siteName}`}
            nothingFoundMessage={t`No language matches`}
            maxDropdownHeight={220}
            comboboxProps={{ withinPortal: false }}
          />
          <Group justify="flex-end">
            <Button size="xs" variant="default" onClick={() => onToggle(false)}>
              <Trans>Done</Trans>
            </Button>
          </Group>
        </Stack>
      </Popover.Dropdown>
    </Popover>
  )
}

/** Suwayomi's mark on a row, in place of the host a built-in source shows. */
function SuwayomiBadge() {
  return (
    <span className="source-provider" data-provider="suwayomi">
      <IconPuzzle size={12} />
      Suwayomi
    </span>
  )
}

/** A source an admin defined. Sits beside the host, which for a custom source is the real site. */
function CustomBadge() {
  return (
    <span className="source-provider" data-provider="custom">
      <IconTool size={12} />
      <Trans>Custom</Trans>
    </span>
  )
}

const REFRESH_WAIT_MS = 4000

/**
 * Every registered source: switch them on or off in the catalogue and rank the enabled ones on the
 * rail. Edits stay local until Save, which writes the whole thing through the priority endpoint
 * once. Disabled sources are appended after the ranked ones, so a source switched back on later
 * joins at the bottom, the same as it does here. With Suwayomi connected, opening this first reads
 * its installed sources, so an extension installed since shows up here, switched off.
 */
/** What the custom source wizard opens on when Manage sources is opened for it. */
export type WizardRequest = { setupUrl: string } | { editId: string }

export function ManageSourcesModal({
  opened, onClose, initialProvider = null, initialSource = null, wizard: wizardRequest = null, closeWithWizard = false,
  onCustomSaved,
}: {
  opened: boolean
  onClose: () => void
  /** Opens with the provider filter already set, as the Suwayomi card does. */
  initialProvider?: ProviderFilter | null
  /** Opens with this source's row in sight and its switch focused. */
  initialSource?: string | null
  /** Opens the custom source wizard on top straight away: from a deep link, or the series page's paste-a-URL field. */
  wizard?: WizardRequest | null
  /** Closing that wizard closes Manage sources too, back to wherever it was opened from. */
  closeWithWizard?: boolean
  /** After the wizard saved a source, for a caller that needs to look again (the series page's URL resolve). */
  onCustomSaved?: (sourceName: string) => void
}) {
  const { t } = useLingui()
  const narrow = usePhoneWidth()
  const { data: sources, isFetching: sourcesFetching } = useSources()
  const priorityQuery = useSourcePriority(opened)
  const { data: priority, isFetching: priorityFetching } = priorityQuery
  const save = useSaveSourcePriority()
  // list-state: the connection only decides whether to wait for a Suwayomi refresh; a failure skips the wait.
  const { data: suwayomi, isPending: suwayomiPending } = useSuwayomiConnection(opened)
  const refresh = useRefreshSuwayomiSources()
  const refreshSources = refresh.mutate
  const contentLabels = useContentLabels()
  const nameOfLanguage = useLanguageNamer()

  const [rail, setRail] = useState<string[]>([])
  const [initialRail, setInitialRail] = useState<string[]>([])
  const [ready, setReady] = useState(false)
  const [refreshState, setRefreshState] = useState<'idle' | 'running' | 'done'>('idle')
  const [refreshGaveUp, setRefreshGaveUp] = useState(false)
  const [pane, setPane] = useState<Pane>('catalogue')
  const [search, setSearch] = useState('')
  const [stateFilter, setStateFilter] = useState<StateFilter>('all')
  const [contentFilter, setContentFilter] = useState<SourceContent[]>([])
  const [adultOnly, setAdultOnly] = useState(false)
  const [languageFilter, setLanguageFilter] = useState<string | null>(null)
  const [providerFilter, setProviderFilter] = useState<ProviderFilter | null>(null)
  const [filtersOpen, setFiltersOpen] = useState(false)
  const [setupFor, setSetupFor] = useState<string | null>(null)
  const [confirmDiscard, setConfirmDiscard] = useState(false)
  const [groupsOpen, setGroupsOpen] = useState(false)
  const searchRef = useRef<HTMLInputElement>(null)
  const queryClient = useQueryClient()
  const { can } = useAuth()
  const isAdmin = can('Admin')
  const { data: customSources } = useCustomSources(opened && isAdmin)
  const { data: sourceProxy } = useSourceProxy(opened && isAdmin)
  const proxied = new Set(sourceProxy?.url ? sourceProxy.sources.map((name) => name.toLowerCase()) : [])
  const deleteCustom = useDeleteCustomSource()
  const [wizard, setWizard] = useState<{
    mode: WizardMode
    id: string | null
    initial: CustomSourceDefinition | null
    startUrl: string | null
  } | null>(null)
  const wizardOpened = useRef(false)
  const [repositoriesOpen, setRepositoriesOpen] = useState(false)
  const [deleting, setDeleting] = useState<SourceInfo | null>(null)

  const suwayomiUrl = suwayomi?.url ?? null
  useEffect(() => {
    if (!opened) {
      setRefreshState('idle')
      return
    }
    if (!suwayomiUrl || refreshState !== 'idle') return
    setRefreshState('running')
    refreshSources(undefined, { onSettled: () => setRefreshState((state) => (state === 'running' ? 'done' : state)) })
  }, [opened, suwayomiUrl, refreshState, refreshSources])
  // An unreachable Suwayomi would otherwise hold the rail back for the request timeout. Past this
  // the modal seeds from what is stored, and the refresh still lands in the catalogue when it ends.
  useEffect(() => {
    if (refreshState !== 'running') {
      setRefreshGaveUp(false)
      return
    }
    const timer = window.setTimeout(() => setRefreshGaveUp(true), REFRESH_WAIT_MS)
    return () => window.clearTimeout(timer)
  }, [refreshState])
  const waitingForSuwayomi = suwayomiPending || (Boolean(suwayomiUrl) && refreshState !== 'done' && !refreshGaveUp)

  // Seed once per opening. A background refetch of the priority must not wipe a draft in progress.
  const seeded = useRef(false)
  useEffect(() => {
    if (!opened) {
      seeded.current = false
      setReady(false)
      return
    }
    // Waiting out a refetch keeps a reopen straight after a save from seeding the pre-save order,
    // and waiting out the Suwayomi refresh keeps a source it just dropped off the rail.
    if (seeded.current || !priority || priorityFetching || sourcesFetching || waitingForSuwayomi) return
    seeded.current = true
    const start = priority.order.filter((name) => !priority.disabled.includes(name))
    setRail(start)
    setInitialRail(start)
    setReady(true)
    setPane('catalogue')
    setSearch('')
    setStateFilter('all')
    setContentFilter([])
    setAdultOnly(false)
    setLanguageFilter(null)
    setProviderFilter(initialProvider)
    setSetupFor(null)
  }, [opened, priority, priorityFetching, sourcesFetching, waitingForSuwayomi, initialProvider])

  // Once per opening, when its row is there.
  const listRef = useRef<HTMLDivElement>(null)
  const shownSource = useRef(false)
  useEffect(() => {
    if (!opened) shownSource.current = false
    if (!opened || !ready || !initialSource || shownSource.current) return
    const frame = requestAnimationFrame(() => {
      shownSource.current = true
      const row = listRef.current?.querySelector<HTMLElement>(`[data-source~="${CSS.escape(initialSource)}"]`)
      row?.scrollIntoView({ block: 'center' })
      row?.classList.add('settings-flash')
      const control = row?.querySelector<HTMLElement>('[role="switch"]') ?? row?.querySelector<HTMLElement>('button')
      control?.focus({ preventScroll: true })
    })
    return () => cancelAnimationFrame(frame)
  }, [opened, ready, initialSource])

  useHotkeys(opened ? [['/', () => searchRef.current?.focus()]] : [])

  const byName = useMemo(() => new Map((sources ?? []).map((s) => [s.name, s])), [sources])
  const labelOf = (name: string) => byName.get(name)?.displayName ?? name
  const railSet = useMemo(() => new Set(rail), [rail])

  const languageCounts = useMemo(() => {
    const counts = new Map<string, number>()
    for (const source of sources ?? []) {
      for (const code of new Set((source.supportedLanguages ?? []).map(baseLanguage))) {
        counts.set(code, (counts.get(code) ?? 0) + 1)
      }
    }
    return [...counts.entries()].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))
  }, [sources])

  const hasSuwayomi = (sources ?? []).some((s) => s.provider === 'suwayomi')
  const hasCustom = (sources ?? []).some((s) => s.provider === 'custom')
  const sites = useMemo(() => {
    const bySite = new Map<string, SourceInfo[]>()
    for (const source of sources ?? []) {
      const site = siteKeyOf(source)
      if (site) bySite.set(site, [...(bySite.get(site) ?? []), source])
    }
    return new Map([...bySite].filter(([, members]) => members.length > 1))
  }, [sources])
  const languageOptions = useMemo(() => {
    const codes = new Map<string, string>()
    const candidates = [
      ...COMMON_LANGUAGES,
      ...(sources ?? []).flatMap((s) => [...(s.supportedLanguages ?? []), s.suwayomi?.lang ?? '']),
    ]
    for (const code of candidates) {
      const key = code.toLowerCase()
      if (!LANGUAGE_CODE.test(code) || MIXED_LANGUAGE.has(key) || codes.has(key)) continue
      codes.set(key, code)
    }
    return [...codes.values()]
      .map((code) => ({ value: code, label: `${nameOfLanguage(code)} (${code})` }))
      .sort((a, b) => a.label.localeCompare(b.label))
  }, [sources, nameOfLanguage])

  const needle = search.trim().toLowerCase()
  const visible = (sources ?? []).filter((source) => {
    const on = railSet.has(source.name)
    if (stateFilter === 'on' && !on) return false
    if (stateFilter === 'off' && on) return false
    if (needle) {
      const haystack = `${source.displayName} ${source.name} ${hostOf(source)}`.toLowerCase()
      if (!haystack.includes(needle)) return false
    }
    if (providerFilter === 'suwayomi' && source.provider !== 'suwayomi') return false
    if (providerFilter === 'custom' && source.provider !== 'custom') return false
    if (providerFilter === 'builtin' && source.provider) return false
    if (adultOnly && source.rating !== 'adult') return false
    if (contentFilter.length && !contentFilter.some((c) => source.content?.includes(c))) return false
    if (languageFilter && !(source.supportedLanguages ?? []).some((code) => baseLanguage(code) === languageFilter)) {
      return false
    }
    return true
  })
  // A site appears once, among the enabled when any of its languages is on, at its best-ranked one.
  const toEntries = (rows: SourceInfo[]) => {
    const entries: CatalogueEntry[] = []
    const seen = new Set<string>()
    for (const source of rows) {
      const site = siteKeyOf(source)
      const members = site ? sites.get(site) : undefined
      if (!site || !members) {
        entries.push({ key: source.name, source })
      } else if (!seen.has(site)) {
        seen.add(site)
        entries.push({ key: `site:${site}`, source, members })
      }
    }
    return entries
  }
  const enabledRows = toEntries(visible
    .filter((source) => railSet.has(source.name))
    .sort((a, b) => rail.indexOf(a.name) - rail.indexOf(b.name)))
  const enabledKeys = new Set(enabledRows.map((entry) => entry.key))
  const disabledRows = toEntries(visible.filter((source) => !railSet.has(source.name)))
    .filter((entry) => !enabledKeys.has(entry.key))
  const activeFilters =
    contentFilter.length + (adultOnly ? 1 : 0) + (languageFilter ? 1 : 0) + (providerFilter ? 1 : 0)

  const initialSet = new Set(initialRail)
  const turnedOn = rail.filter((name) => !initialSet.has(name)).length
  const turnedOff = initialRail.filter((name) => !railSet.has(name)).length
  const orderChanged =
    initialRail.filter((name) => railSet.has(name)).join() !== rail.filter((name) => initialSet.has(name)).join()
  const dirty = turnedOn > 0 || turnedOff > 0 || orderChanged
  const guardUnload = opened && dirty

  useEffect(() => {
    if (!guardUnload) return
    const warn = (e: BeforeUnloadEvent) => e.preventDefault()
    window.addEventListener('beforeunload', warn)
    return () => window.removeEventListener('beforeunload', warn)
  }, [guardUnload])

  function toggle(name: string, on: boolean) {
    setRail((current) => (on ? [...current.filter((n) => n !== name), name] : current.filter((n) => n !== name)))
  }

  /** Languages picked for a site keep their rank; new ones join the bottom, like a switched-on source. */
  function pickLanguages(members: SourceInfo[], picked: string[]) {
    const memberNames = new Set(members.map((m) => m.name))
    const wanted = new Set(picked)
    setRail((current) => [
      ...current.filter((name) => !memberNames.has(name) || wanted.has(name)),
      ...picked.filter((name) => !current.includes(name)),
    ])
  }

  function resetToDefaults() {
    if (!sources) return
    setRail(
      sources
        .filter((s) => s.defaultEnabled ?? railSet.has(s.name))
        .sort((a, b) => (a.defaultRank ?? Infinity) - (b.defaultRank ?? Infinity))
        .map((s) => s.name),
    )
  }

  function clearFilters() {
    setContentFilter([])
    setAdultOnly(false)
    setLanguageFilter(null)
    setProviderFilter(null)
  }

  function openEditById(id: string) {
    const entry = customSources?.find((e) => e.id === id)
    setWizard({ mode: 'edit', id, initial: entry?.definition ?? { id }, startUrl: null })
  }

  function openEdit(source: SourceInfo) {
    if (source.custom?.id) openEditById(source.custom.id)
  }

  // A request to open the wizard is honoured once per opening, and an edit waits for the list it reads from.
  useEffect(() => {
    if (!opened) {
      wizardOpened.current = false
      return
    }
    if (!wizardRequest || wizardOpened.current || !isAdmin) return
    if ('setupUrl' in wizardRequest) {
      wizardOpened.current = true
      setWizard({ mode: 'setup', id: null, initial: null, startUrl: wizardRequest.setupUrl })
    } else if (customSources) {
      wizardOpened.current = true
      openEditById(wizardRequest.editId)
    }
  }, [opened, wizardRequest, customSources, isAdmin])

  async function exportDefinition(source: SourceInfo) {
    const id = source.custom?.id
    if (!id) return
    try {
      const definition = await fetchCustomSourceExport(id)
      const url = URL.createObjectURL(new Blob([JSON.stringify(definition, null, 2)], { type: 'application/json' }))
      const a = document.createElement('a')
      a.href = url
      a.download = `${id}.json`
      document.body.appendChild(a)
      a.click()
      a.remove()
      URL.revokeObjectURL(url)
    } catch (error) {
      notifications.show({ message: errorText(error), color: 'var(--danger)' })
    }
  }

  /**
   * The server saved it at once and a new one is already on, at the bottom of its priority list.
   * Both copies of the rail get it, so it doesn't read as an unsaved change here.
   */
  function customSaved(sourceName: string, created: boolean) {
    if (created) {
      const add = (current: string[]) => (current.includes(sourceName) ? current : [...current, sourceName])
      setRail(add)
      setInitialRail(add)
    }
    notifications.show({ message: now`Saved`, color: 'var(--ok)' })
    onCustomSaved?.(sourceName)
  }

  function confirmDelete() {
    const target = deleting
    const id = target?.custom?.id
    if (!target || !id) return
    deleteCustom.mutate(id, {
      onSuccess: () => {
        const drop = (current: string[]) => current.filter((name) => name !== target.name)
        setRail(drop)
        setInitialRail(drop)
        // Until the refetch lands, Save would still send the deleted name and the server would refuse it.
        queryClient.setQueryData<SourceInfo[]>(['sources'], (current) => current?.filter((s) => s.name !== target.name))
        setDeleting(null)
      },
      onError: (error) => notifications.show({ message: errorText(error), color: 'var(--danger)' }),
    })
  }

  function close() {
    save.reset()
    refresh.reset()
    setConfirmDiscard(false)
    onClose()
  }

  // Cancel's: the window's own ways out ask by themselves, from `dirty`.
  function requestClose() {
    if (dirty) {
      setConfirmDiscard(true)
    } else {
      close()
    }
  }

  function submit() {
    // Disabled sources keep their stored index so an off/on cycle restores their rank; the enabled
    // slots are refilled in rail order, and anything the stored order never had goes last.
    // A Suwayomi refresh can drop a source between seeding and saving; the server refuses unknown
    // names, so both the rail and the stored order are held to what the catalogue has now.
    const stored = (priority?.order ?? []).filter((name) => byName.has(name))
    const storedSet = new Set(stored)
    const known = rail.filter((name) => byName.has(name))
    const queue = known.filter((name) => storedSet.has(name))
    const order = stored.map((name) => (railSet.has(name) ? queue.shift()! : name))
    for (const name of [...known, ...(sources ?? []).map((s) => s.name)]) {
      if (!storedSet.has(name) && !order.includes(name)) order.push(name)
    }
    save.mutate(
      { order, disabled: order.filter((name) => !railSet.has(name)) },
      {
        onSuccess: () => {
          notifications.show({ message: now`Saved`, color: 'var(--ok)' })
          close()
        },
      },
    )
  }

  const total = sources?.length ?? 0
  const siteRow = (key: string, members: SourceInfo[]) => {
    const first = members[0]
    const siteName = first.suwayomi?.siteName ?? first.displayName
    const picked = members.filter((m) => railSet.has(m.name)).map((m) => m.name)
    const languagesOn = picked.length
    const ratings = new Set(members.map((m) => m.rating))
    // The tags speak for the site: every language it has, and its strictest rating.
    const site: SourceInfo = {
      ...first,
      supportedLanguages: members.flatMap((m) => m.supportedLanguages ?? []),
      rating: ratings.has('adult') ? 'adult' : ratings.has('mature') ? 'mature' : first.rating,
      quality: null,
    }
    return (
      <div
        key={key}
        className="source-row"
        data-off={languagesOn === 0 || undefined}
        data-source={members.map((m) => m.name).join(' ')}
      >
        <SourceIcon name={first.name} label={siteName} size={36} />
        <div style={{ minWidth: 0 }}>
          <div className="source-row-name">
            <span>{siteName}</span>
            <SuwayomiBadge />
            <span className="source-row-host">
              <Plural value={languagesOn} _0="No languages on" one="# language on" other="# languages on" />
            </span>
          </div>
          <SourceTags source={site} contentLabels={contentLabels} nameOfLanguage={nameOfLanguage} />
        </div>
        <SuwayomiLanguagePicker
          siteName={siteName}
          members={members}
          selected={picked}
          onChange={(names) => pickLanguages(members, names)}
          opened={setupFor === key}
          onToggle={(open) => setSetupFor(open ? key : null)}
          nameOfLanguage={nameOfLanguage}
        />
      </div>
    )
  }

  const row = ({ key, source, members }: CatalogueEntry) => {
    if (members) return siteRow(key, members)
    const on = railSet.has(source.name)
    const label = source.displayName
    const needsSetup = source.suwayomi?.needsSetup ?? false
    return (
      <div key={source.name} className="source-row" data-off={!on || undefined} data-source={source.name}>
        <SourceIcon name={source.name} label={label} size={36} />
        <div style={{ minWidth: 0 }}>
          <div className="source-row-name">
            <span>{label}</span>
            {source.provider === 'suwayomi'
              ? <SuwayomiBadge />
              : <span className="source-row-host">{sourceHost(source.baseUrl)}</span>}
            {source.provider === 'custom' && <CustomBadge />}
          </div>
          <SourceTags
            source={source}
            contentLabels={contentLabels}
            nameOfLanguage={nameOfLanguage}
            proxied={proxied.has(source.name.toLowerCase())}
          />
        </div>
        <Group gap={8} wrap="nowrap">
          {source.scanlationGroups && isAdmin && (
            <Tooltip label={t`Scanlation groups`}>
              <ActionIcon
                variant="subtle"
                color="var(--neutral)"
                aria-label={t`Scanlation groups for ${label}`}
                onClick={() => setGroupsOpen(true)}
              >
                <IconUsers size={16} />
              </ActionIcon>
            </Tooltip>
          )}
          {source.custom && isAdmin && (
            <Menu position="bottom-end" withinPortal sheetTitle={label}>
              <Menu.Target>
                <OverflowButton aria-label={t`More for ${label}`} />
              </Menu.Target>
              <Menu.Dropdown>
                <Menu.Item leftSection={<IconPencil size={16} />} onClick={() => openEdit(source)}>
                  <Trans>Edit</Trans>
                </Menu.Item>
                <Menu.Item leftSection={<IconDownload size={16} />} onClick={() => void exportDefinition(source)}>
                  <Trans>Export</Trans>
                </Menu.Item>
                <Menu.Item leftSection={<IconTrash size={16} />} color="var(--danger)" onClick={() => setDeleting(source)}>
                  <Trans>Delete</Trans>
                </Menu.Item>
              </Menu.Dropdown>
            </Menu>
          )}
          {source.suwayomi?.mixedLanguage && (
            <SuwayomiLanguageSetup
              source={source}
              options={languageOptions}
              opened={setupFor === source.name}
              onToggle={(open) => setSetupFor(open ? source.name : null)}
              onSaved={() => toggle(source.name, true)}
            />
          )}
          <Tooltip
            label={t`Pick a chapter language first`}
            disabled={!needsSetup}
            events={{ hover: true, focus: true, touch: true }}
          >
            <span>
              <Switch
                checked={on && !needsSetup}
                disabled={needsSetup}
                onChange={(e) => toggle(source.name, e.currentTarget.checked)}
                aria-label={t`Enable ${label}`}
              />
            </span>
          </Tooltip>
        </Group>
      </div>
    )
  }

  const enabledCount = rail.length
  const onCount = (sources ?? []).filter((s) => railSet.has(s.name)).length
  const catalogue = (
    <section className="source-manager-catalogue">
      <div className="source-manager-tools">
        <SearchInput
          ref={searchRef}
          value={search}
          onChange={(e) => setSearch(e.currentTarget.value)}
          placeholder={plural(total, { one: 'Search # source', other: 'Search # sources' })}
          aria-label={t`Search sources`}
          onClear={() => setSearch('')}
          idleSection={narrow ? undefined : <Kbd size="xs">/</Kbd>}
          style={{ flex: '1 1 200px', minWidth: 160 }}
        />
        {isAdmin && (
          <Menu position="bottom-end" withinPortal>
            <Menu.Target>
              <Button variant="default" leftSection={<IconPlus size={16} />}>
                <Trans>Add source</Trans>
              </Button>
            </Menu.Target>
            <Menu.Dropdown>
              <Menu.Item leftSection={<IconWorldWww size={16} />} onClick={() => setWizard({ mode: 'setup', id: null, initial: null, startUrl: null })}>
                <Trans>Set up a site</Trans>
              </Menu.Item>
              <Menu.Item leftSection={<IconFileImport size={16} />} onClick={() => setWizard({ mode: 'import', id: null, initial: {}, startUrl: null })}>
                <Trans>Import definition</Trans>
              </Menu.Item>
              <Menu.Item leftSection={<IconPackages size={16} />} onClick={() => setRepositoriesOpen(true)}>
                <Trans>Repositories</Trans>
              </Menu.Item>
            </Menu.Dropdown>
          </Menu>
        )}
        <div className="source-manager-filters">
          <TagChips>
            {([
              ['all', t`All`, total],
              ['on', t`Enabled`, onCount],
              ['off', t`Disabled`, total - onCount],
            ] as const).map(([value, chipLabel, count]) => (
              <TagChip key={value} active={stateFilter === value} count={count} onClick={() => setStateFilter(value)}>
                {chipLabel}
              </TagChip>
            ))}
          </TagChips>
          <FilterMultiMenuButton
            icon={IconBook}
            label={t`Content`}
            options={CONTENT_ORDER.map((c) => ({ value: c, label: contentLabels[c] }))}
            value={contentFilter}
            onChange={(v) => setContentFilter(v as SourceContent[])}
            onOpenChange={setFiltersOpen}
          />
          {languageCounts.length > 0 && (
            <FilterMenuButton
              icon={IconLanguage}
              label={t`Language`}
              anyLabel={t`Any language`}
              options={languageCounts.map(([code, count]) => ({ value: code, label: nameOfLanguage(code), count }))}
              value={languageFilter}
              onChange={setLanguageFilter}
              onOpenChange={setFiltersOpen}
            />
          )}
          {(hasSuwayomi || hasCustom) && (
            <FilterMenuButton
              icon={IconPuzzle}
              label={t`Provider`}
              anyLabel={t`Any provider`}
              options={[
                { value: 'builtin', label: t`Built in` },
                ...(hasSuwayomi ? [{ value: 'suwayomi', label: 'Suwayomi' }] : []),
                ...(hasCustom ? [{ value: 'custom', label: t`Custom` }] : []),
              ]}
              value={providerFilter}
              onChange={(v) => setProviderFilter(v as ProviderFilter | null)}
              onOpenChange={setFiltersOpen}
            />
          )}
          <UnstyledButton
            className="filter-bar-button"
            data-active={adultOnly || undefined}
            aria-pressed={adultOnly}
            onClick={() => setAdultOnly(!adultOnly)}
          >
            <IconShield size={16} aria-hidden className="filter-bar-button-icon" />
            <span>
              <Trans>18+ only</Trans>
            </span>
          </UnstyledButton>
          {activeFilters > 0 && (
            <Button variant="subtle" color="var(--neutral)" size="xs" onClick={clearFilters}>
              <Trans>Clear</Trans>
            </Button>
          )}
        </div>
      </div>
      <div className="source-manager-list" ref={listRef}>
        {refresh.data && !refresh.data.reachable && (
          <Callout tone="warn" role="alert" mb="xs">
            {refresh.data.error}{' '}
            <Trans>The Suwayomi sources below are the ones it listed last time.</Trans>
          </Callout>
        )}
        {!ready && <DelayedLoader py={32} size="sm" />}
        {ready && enabledRows.length > 0 && (
          <>
            <div className="source-manager-group">
              <span><Trans>Enabled</Trans></span>
              <span>{enabledRows.length}</span>
            </div>
            {enabledRows.map(row)}
          </>
        )}
        {ready && disabledRows.length > 0 && (
          <>
            <div className="source-manager-group">
              <span><Trans>Disabled</Trans></span>
              <span>{disabledRows.length}</span>
            </div>
            {disabledRows.map(row)}
          </>
        )}
        {ready && visible.length === 0 && sources && (
          <div className="source-manager-empty">
            <EmptyState
              compact
              framed
              mood="asking"
              title={t`No sources match`}
              actionLabel={search.trim() || activeFilters > 0 ? t`Clear filters` : undefined}
              onAction={() => {
                setSearch('')
                clearFilters()
              }}
            />
          </div>
        )}
      </div>
    </section>
  )

  const priorityRail = (
    <aside className="source-rail">
      <div className="source-rail-head">
        <Group justify="space-between" gap="xs">
          <Text size="sm" fw={600} c="var(--ink-hi)"><Trans>Priority</Trans></Text>
          {ready && (
            <Text size="xs" c="var(--ink-4)">
              <Plural value={enabledCount} one="# enabled" other="# enabled" />
            </Text>
          )}
        </Group>
        <Text size="xs" c="var(--ink-3)" mt={4}>
          <Trans>Top source is tried first when several carry the same series.</Trans>
        </Text>
      </div>
      <div className="source-rail-list">
        {ready ? (
          <PriorityRail items={rail} onChange={setRail} labelOf={labelOf} />
        ) : priorityQuery.isError ? (
          <ListError
            title={t`Couldn't load the priority order`}
            error={priorityQuery.error}
            onRetry={() => void priorityQuery.refetch()}
            retrying={priorityQuery.isFetching}
          />
        ) : (
          <SkeletonRows rows={4} height={36} />
        )}
      </div>
      <div className="source-rail-foot">
        <IconArrowUp size={13} />
        <Trans>Newly enabled sources join at the bottom.</Trans>
      </div>
    </aside>
  )

  return (
    <>
    <Modal
      opened={opened}
      onClose={close}
      size={MODAL_SIZE.xwide}
      closeOnEscape={!filtersOpen && !setupFor && !groupsOpen}
      phone="full"
      dirty={dirty}
      closeButtonProps={{ 'aria-label': t`Close` }}
      styles={{
        content: narrow ? undefined : { height: 'min(860px, 92dvh)' },
        body: { padding: 0, display: 'flex', flexDirection: 'column', overflow: 'hidden' },
      }}
      title={<ModalHeading title={<Trans>Manage sources</Trans>} />}
    >
      <div className="source-manager" data-narrow={narrow || undefined}>
        {narrow && (
          <Tabs value={pane} onChange={(v) => setPane(v === 'priority' ? 'priority' : 'catalogue')}>
            <Tabs.List grow>
              <Tabs.Tab value="catalogue"><Trans>All sources</Trans></Tabs.Tab>
              <Tabs.Tab value="priority"><Trans>Priority</Trans></Tabs.Tab>
            </Tabs.List>
          </Tabs>
        )}
        {/* Side by side in a wide window, where there are no tabs. */}
        <TabStage value={narrow ? pane : 'catalogue'} className="source-manager-stage" bodyClassName="source-manager-body">
          {(!narrow || pane === 'catalogue') && catalogue}
          {(!narrow || pane === 'priority') && priorityRail}
        </TabStage>
        <ModalFooter status={<DirtySummary turnedOn={turnedOn} turnedOff={turnedOff} orderChanged={orderChanged} />}>
          <Button variant="subtle" color="var(--neutral)" onClick={resetToDefaults} disabled={!sources}>
            <Trans>Reset to defaults</Trans>
          </Button>
          <Button variant="default" onClick={requestClose} disabled={save.isPending}>
            <Trans>Cancel</Trans>
          </Button>
          <Button onClick={submit} disabled={!dirty || !priority} loading={save.isPending}>
            <Trans>Save changes</Trans>
          </Button>
        </ModalFooter>
      </div>
    </Modal>
    <ConfirmDialog
      opened={confirmDiscard}
      onClose={() => setConfirmDiscard(false)}
      title={<Trans>Discard changes?</Trans>}
      confirmLabel={<Trans>Discard</Trans>}
      onConfirm={close}
    >
      <Trans>Your source changes have not been saved. Closing now discards them.</Trans>
    </ConfirmDialog>
    {isAdmin && (
      <CustomSourceWizard
        opened={wizard !== null}
        onClose={() => {
          setWizard(null)
          if (closeWithWizard) onClose()
        }}
        mode={wizard?.mode ?? 'setup'}
        editingId={wizard?.id ?? null}
        initial={wizard?.initial ?? null}
        startUrl={wizard?.startUrl ?? null}
        onSaved={customSaved}
        onEditExisting={openEditById}
        state={wizard?.id ? sources?.find((s) => s.custom?.id === wizard.id)?.custom ?? null : null}
      />
    )}
    {isAdmin && (
      <GlobalScanlationGroupsModal
        opened={groupsOpen}
        onClose={() => setGroupsOpen(false)}
        onSaved={() => notifications.show({ message: now`Saved`, color: 'var(--ok)' })}
      />
    )}
    {isAdmin && (
      <CustomRepositoriesPanel opened={repositoriesOpen} onClose={() => setRepositoriesOpen(false)} />
    )}
    <ConfirmDialog
      opened={deleting !== null}
      onClose={() => setDeleting(null)}
      title={<Trans>Delete custom source?</Trans>}
      confirmLabel={<Trans>Delete</Trans>}
      onConfirm={confirmDelete}
      loading={deleteCustom.isPending}
    >
      <DeleteCustomSourceText
        name={deleting?.displayName ?? ''}
        linked={customSources?.find((e) => e.id === deleting?.custom?.id)?.linkedSeries ?? 0}
      />
    </ConfirmDialog>
    </>
  )
}

function DeleteCustomSourceText({ name, linked }: { name: string; linked: number }) {
  return (
    <Stack gap={6}>
      <span><Trans>Maki stops reading {name}. Export it first if you may want it back.</Trans></span>
      {linked > 0 && (
        <span>
          <Plural
            value={linked}
            one="# series stays linked to it and stops updating from it. Importing the same definition again picks the link back up."
            other="# series stay linked to it and stop updating from it. Importing the same definition again picks the links back up."
          />
        </span>
      )}
    </Stack>
  )
}

function DirtySummary({ turnedOn, turnedOff, orderChanged }: {
  turnedOn: number
  turnedOff: number
  orderChanged: boolean
}) {
  const parts: ReactNode[] = []
  if (turnedOn > 0) parts.push(<Plural key="on" value={turnedOn} one="# turned on" other="# turned on" />)
  if (turnedOff > 0) parts.push(<Plural key="off" value={turnedOff} one="# turned off" other="# turned off" />)
  if (orderChanged) parts.push(<Trans key="order">Order changed</Trans>)
  return (
    <Text component="div" size="xs" c="var(--ink-3)">
      {parts.length === 0 ? <Trans>No changes yet</Trans> : <MetaList items={parts} />}
    </Text>
  )
}
