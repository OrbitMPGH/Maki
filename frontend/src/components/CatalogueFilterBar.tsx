import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode, type RefObject } from 'react'
import { ActionIcon, Button, Menu, NumberInput, Popover, RangeSlider, TextInput, UnstyledButton, VisuallyHidden } from '@mantine/core'
import { useDebouncedValue, useElementSize } from '@mantine/hooks'
import { Trans, useLingui } from '@lingui/react/macro'
import { afterPaint } from '../lib/afterPaint'
import { IconActivity, IconBook, IconCalendar, IconCheck, IconChevronDown, IconDeviceFloppy, IconDots, IconPlus, IconRuler, IconSearch, IconShield, IconSitemap, IconStar, IconTag, IconUsers, type Icon } from '../lib/icons'
import { allowedContentRatings, CONTENT_RATING_LABELS, useMetadataSearch, useSeries, type CatalogueRule, type CatalogueTerm } from '../api/hooks'
import { useLibraryCoverLookup } from '../api/seriesLookup'
import { useAuth } from '../auth/AuthProvider'
import { useLabel } from '../i18n-context'
import { formatFixedDecimal } from '../format'
import { levelOf, liveRules, TermFilters, TermPageNest, TierDot, useLevelLabels } from './CatalogueRules'
import { CreditPicker } from './CreditPicker'
import { HiddenContentMenuItem, HiddenContentModal } from './DiscoverPresets'
import { LazyOverlay } from './LazyOverlay'
import { MinRatingSlider } from './MinRatingSlider'
import { DrillBack, DrillRow, useDrillPages } from './ui/DrillPanel'
import { DrillPanes } from './ui/DrillPanes'
import { contentRatingVisual, seriesStatusVisual, statusColor } from './ui/status'
import { CHAPTER_MAX, CHAPTER_MIN, YEAR_MAX, YEAR_MIN, useGenreOptions, useStatusOptions, useTypeOptions, type CatalogueFilterControls } from './CatalogueFilters'

export interface FilterSlot {
  id: string
  icon: Icon
  label: string
  title?: string
  value: ReactNode
  thumb?: ReactNode
  width?: number
  onClear: () => void
  editor: ReactNode
}

const ADD_ID = '__add'
const BAR_GAP = 6
const DIVIDER_WIDTH = 15
const ADD_WIDTH = 120
const RATING_PRESETS = [0, 7, 8, 9]
const STATUS_VISUAL: Record<string, string> = { releasing: 'Ongoing', completed: 'Completed', hiatus: 'Hiatus', cancelled: 'Cancelled' }
const popoverWidth = (width = 340) => `min(${width}px, calc(100vw - 32px))`

export function CatalogueFilterBar({
  slots,
  isCustomized,
  onReset,
  saved,
  count,
  onSaveAsDefault,
  savingDefault = false,
  menu = true,
  onOpenChange,
  pending = false,
}: {
  slots: FilterSlot[]
  isCustomized: boolean
  onReset: () => void
  saved?: ReactNode
  count?: ReactNode
  onSaveAsDefault?: () => void
  savingDefault?: boolean
  menu?: boolean
  onOpenChange?: (opened: boolean) => void
  pending?: boolean
}) {
  const { t } = useLingui()
  const [hiddenOpen, setHiddenOpen] = useState(false)
  const [openId, setOpenId] = useState<string | null>(null)
  const anyOpen = openId !== null
  useEffect(() => {
    if (!anyOpen) return
    onOpenChange?.(true)
    return () => onOpenChange?.(false)
  }, [anyOpen, onOpenChange])

  const setKey = slots.filter((s) => s.value != null).map((s) => s.id).join(',')
  const [frozenKey, setFrozenKey] = useState(setKey)
  if (openId === null && frozenKey !== setKey) setFrozenKey(setKey)
  const setIds = new Set(frozenKey.split(',').filter(Boolean))
  const leading = slots.filter((s) => setIds.has(s.id))
  const trailing = slots.filter((s) => !setIds.has(s.id))

  const { ref: sizeRef, width: rowWidth } = useElementSize<HTMLDivElement>()
  const rowRef = useRef<HTMLDivElement | null>(null)
  const widths = useRef<Record<string, number>>({})
  const [shown, setShown] = useState(trailing.length)
  const trailingKey = trailing.map((s) => s.id).join(',')
  const leadingKey = leading.map((s) => s.id).join(',')

  useEffect(() => {
    const row = rowRef.current
    if (!row || openId !== null) return
    return afterPaint(() => {
      row.querySelectorAll<HTMLElement>('[data-slot]').forEach((el) => { widths.current[el.dataset.slot!] = el.offsetWidth })
      const widthOf = (id: string) => (widths.current[id] ?? 110) + BAR_GAP
      const leadingIds = leadingKey ? leadingKey.split(',') : []
      const trailingIds = trailingKey ? trailingKey.split(',') : []
      let used = leadingIds.reduce((sum, id) => sum + widthOf(`${id}:set`), 0) + DIVIDER_WIDTH
      let fit = 0
      const available = row.clientWidth
      for (let i = 0; i < trailingIds.length; i++) {
        if (used + widthOf(trailingIds[i]) + (i < trailingIds.length - 1 ? ADD_WIDTH : 0) > available) break
        used += widthOf(trailingIds[i])
        fit++
      }
      setShown((prev) => (prev === fit ? prev : fit))
    })
  }, [leadingKey, trailingKey, openId, rowWidth])

  const rowCallbackRef = useCallback((node: HTMLDivElement | null) => { rowRef.current = node; sizeRef(node) }, [sizeRef])
  const visibleTrailing = trailing.slice(0, shown)
  const folded = trailing.slice(shown)
  const button = (slot: FilterSlot) => (
    <FilterButton key={slot.id} slot={slot} opened={openId === slot.id} onOpen={() => setOpenId(slot.id)} onClose={() => setOpenId((id) => (id === slot.id ? null : id))} />
  )

  return (
    <div className="filter-bar" data-no-count={count == null || undefined} style={pending ? { visibility: 'hidden' } : undefined}>
      <div ref={rowCallbackRef} className="filter-bar-row" role="toolbar" aria-label={t`Filters`}>
        {leading.map(button)}
        {leading.length > 0 && visibleTrailing.length > 0 && <span className="filter-bar-divider" aria-hidden />}
        {visibleTrailing.map(button)}
        {folded.length > 0 && (
          <AddFilterButton slots={folded} opened={openId === ADD_ID} onOpen={() => setOpenId(ADD_ID)} onClose={() => setOpenId((id) => (id === ADD_ID ? null : id))} />
        )}
      </div>
      <div className="filter-bar-end">
        {count}
        {saved}
        {isCustomized && <Button variant="subtle" size="xs" onClick={onReset}><Trans>Reset</Trans></Button>}
        {menu && (
          <Menu position="bottom-end" withinPortal>
            <Menu.Target>
              <ActionIcon variant="default" size="input-xs" aria-label={t`More filter actions`}><IconDots size={16} /></ActionIcon>
            </Menu.Target>
            <Menu.Dropdown>
              {onSaveAsDefault && (
                <Menu.Item leftSection={<IconDeviceFloppy size={16} />} disabled={savingDefault} onClick={onSaveAsDefault}>
                  {isCustomized ? <Trans>Save as default</Trans> : <Trans>Clear default</Trans>}
                </Menu.Item>
              )}
              <HiddenContentMenuItem onOpen={() => setHiddenOpen(true)} />
            </Menu.Dropdown>
          </Menu>
        )}
      </div>
      <LazyOverlay open={hiddenOpen}>
        {(committed, onExited) => <HiddenContentModal opened={committed && hiddenOpen} onExited={onExited} onClose={() => setHiddenOpen(false)} />}
      </LazyOverlay>
    </div>
  )
}

function useDismissOutside(opened: boolean, target: RefObject<HTMLElement | null>, dropdown: RefObject<HTMLElement | null>, onClose: () => void) {
  const close = useRef(onClose)
  useEffect(() => { close.current = onClose })
  useEffect(() => {
    if (!opened) return
    const onPointer = (event: PointerEvent) => {
      const el = event.target as Element | null
      if (!el || target.current?.contains(el) || dropdown.current?.contains(el)) return
      if (el.closest('[data-portal]')) {
        const layer = el.closest('[data-position], [role="dialog"]')
        if (!layer || !target.current || !layer.contains(target.current)) return
      }
      close.current()
    }
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || event.defaultPrevented) return
      const el = event.target as Element | null
      if (!el) return
      const inDropdown = dropdown.current?.contains(el) ?? false
      if (!inDropdown && !target.current?.contains(el)) return
      if (inDropdown && el.closest('[aria-expanded="true"]')) return
      close.current()
    }
    document.addEventListener('pointerdown', onPointer, true)
    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('pointerdown', onPointer, true)
      document.removeEventListener('keydown', onKey)
    }
  }, [opened, target, dropdown])
}

function FilterPopover({
  opened,
  width,
  dropdownClass,
  onOpen,
  onClose,
  trigger,
  children,
}: {
  opened: boolean
  width: number
  dropdownClass: string
  onOpen: () => void
  onClose: () => void
  trigger: (ref: RefObject<HTMLButtonElement | null>) => ReactNode
  children: ReactNode
}) {
  const targetRef = useRef<HTMLButtonElement>(null)
  const dropdownRef = useRef<HTMLDivElement>(null)
  useDismissOutside(opened, targetRef, dropdownRef, onClose)
  return (
    <Popover opened={opened} onChange={(o) => (o ? onOpen() : onClose())} position="bottom-start" width={popoverWidth(width)} closeOnClickOutside={false} closeOnEscape={false} trapFocus returnFocus withinPortal>
      <Popover.Target>{trigger(targetRef)}</Popover.Target>
      <Popover.Dropdown ref={dropdownRef} className={dropdownClass}>{children}</Popover.Dropdown>
    </Popover>
  )
}

function FilterButton({ slot, opened, onOpen, onClose }: { slot: FilterSlot; opened: boolean; onOpen: () => void; onClose: () => void }) {
  const set = slot.value != null
  const SlotIcon = slot.icon
  return (
    <FilterPopover
      opened={opened}
      width={slot.width ?? 340}
      dropdownClass="filter-bar-pop"
      onOpen={onOpen}
      onClose={onClose}
      trigger={(ref) => (
        <UnstyledButton ref={ref} className="filter-bar-button" data-slot={set ? `${slot.id}:set` : slot.id} data-active={set || undefined} data-open={opened || undefined} aria-expanded={opened} onClick={() => (opened ? onClose() : onOpen())}>
          {set && slot.thumb ? slot.thumb : <SlotIcon size={16} aria-hidden className="filter-bar-button-icon" />}
          {set ? <span className="filter-bar-button-value"><VisuallyHidden>{slot.label}: </VisuallyHidden>{slot.value}</span> : <span>{slot.label}</span>}
          <IconChevronDown size={16} aria-hidden className="filter-bar-button-chevron" />
        </UnstyledButton>
      )}
    >
      <div className="filter-bar-pop-head">
        <SlotIcon size={16} aria-hidden className="filter-bar-button-icon" />
        <span className="filter-bar-pop-title">{slot.title ?? slot.label}</span>
        <Button variant="subtle" size="compact-xs" color="var(--ink-2)" data-disabled={slot.value == null || undefined} aria-disabled={slot.value == null} onClick={() => { if (slot.value != null) slot.onClear() }}>
          <Trans>Clear</Trans>
        </Button>
      </div>
      <div className="filter-bar-pop-body">{slot.editor}</div>
    </FilterPopover>
  )
}

function AddFilterButton({ slots, opened, onOpen, onClose }: { slots: FilterSlot[]; opened: boolean; onOpen: () => void; onClose: () => void }) {
  const { t } = useLingui()
  const parents = useMemo(() => Object.fromEntries([['root', 'root'], ...slots.map((s) => [s.id, 'root'])]) as Record<string, string>, [slots])
  const drill = useDrillPages<string>('root', parents)
  const [termPage, setTermPage] = useState(false)
  const current = slots.find((s) => s.id === drill.page)
  const close = () => { onClose(); drill.reset() }
  return (
    <FilterPopover
      opened={opened}
      width={Math.max(current?.width ?? 320, 320)}
      dropdownClass="filter-bar-pop filter-bar-pop-drill"
      onOpen={onOpen}
      onClose={close}
      trigger={(ref) => (
        <UnstyledButton ref={ref} className="filter-bar-button filter-bar-add" data-open={opened || undefined} aria-expanded={opened} onClick={() => (opened ? close() : onOpen())}>
          <IconPlus size={16} aria-hidden />
          <span><Trans>Add filter</Trans></span>
        </UnstyledButton>
      )}
    >
      <DrillPanes page={drill.page} depth={drill.depth}>
        {current ? (
          <div>
            {!termPage && <DrillBack ref={drill.backRef} title={current.title ?? current.label} onBack={drill.back} />}
            <div className="filter-bar-pop-body">
              <TermPageNest.Provider value={setTermPage}>{current.editor}</TermPageNest.Provider>
            </div>
          </div>
        ) : (
          <div className="filter-bar-drill-rows">
            {slots.map((s) => (
              <DrillRow key={s.id} ref={drill.rowRef(s.id)} icon={s.icon} label={s.title ?? s.label} value={s.value ?? t`Any`} active={s.value != null} onClick={() => drill.open(s.id)} />
            ))}
          </div>
        )}
      </DrillPanes>
    </FilterPopover>
  )
}

export function ToggleChips({ label, options, value, onChange }: { label: string; options: { value: string; label: string; color?: string }[]; value: string[]; onChange: (value: string[]) => void }) {
  return (
    <div className="tag-chips" role="group" aria-label={label}>
      {options.map((o) => {
        const on = value.includes(o.value)
        return (
          <button key={o.value} type="button" className="tag-chip filter-chip" data-interactive data-on={on || undefined} aria-pressed={on} onClick={() => onChange(on ? value.filter((v) => v !== o.value) : [...value, o.value])}>
            <span className="tag-chip-body">
              {o.color && <span className="filter-chip-dot" style={{ background: o.color }} aria-hidden />}
              {o.label}
            </span>
          </button>
        )
      })}
    </div>
  )
}

function PresetChips({ items }: { items: { key: string | number; label: string; active: boolean; onClick: () => void }[] }) {
  return (
    <div className="tag-chips filter-presets">
      {items.map((p) => (
        <button key={p.key} type="button" className="tag-chip filter-chip" data-interactive data-on={p.active || undefined} aria-pressed={p.active} onClick={p.onClick}>
          <span className="tag-chip-body">{p.label}</span>
        </button>
      ))}
    </div>
  )
}

function RangeEditor({ min, max, step = 1, value, onChange, fromLabel, toLabel, presets }: { min: number; max: number; step?: number; value: [number, number]; onChange: (value: [number, number]) => void; fromLabel: string; toLabel: string; presets: { label: string; value: [number, number] }[] }) {
  return (
    <div className="filter-range">
      <RangeSlider min={min} max={max} step={step} minRange={0} value={value} onChange={onChange} thumbFromLabel={fromLabel} thumbToLabel={toLabel} label={null} />
      <div className="filter-range-inputs">
        <BoundInput label={fromLabel} min={min} max={max} value={value[0]} onCommit={(v) => onChange([Math.min(v, value[1]), value[1]])} />
        <BoundInput label={toLabel} min={min} max={max} value={value[1]} onCommit={(v) => onChange([value[0], Math.max(v, value[0])])} />
      </div>
      <PresetChips items={presets.map((p) => ({ key: p.label, label: p.label, active: p.value[0] === value[0] && p.value[1] === value[1], onClick: () => onChange(p.value) }))} />
    </div>
  )
}

function BoundInput({ label, min, max, value, onCommit }: { label: string; min: number; max: number; value: number; onCommit: (value: number) => void }) {
  const [draft, setDraft] = useState<string | number>(value)
  const [shown, setShown] = useState(value)
  if (shown !== value) { setShown(value); setDraft(value) }
  const commit = () => {
    const n = typeof draft === 'number' ? draft : Number.parseInt(draft, 10)
    if (Number.isNaN(n)) { setDraft(value); return }
    const clamped = Math.min(max, Math.max(min, Math.round(n)))
    setDraft(clamped)
    if (clamped !== value) onCommit(clamped)
  }
  return <NumberInput size="xs" aria-label={label} min={min} max={max} clampBehavior="none" allowDecimal={false} value={draft} onChange={setDraft} onBlur={commit} onKeyDown={(e) => { if (e.key === 'Enter') commit() }} />
}

function RatingEditor({ value, onChange }: { value: number; onChange: (value: number) => void }) {
  const { t } = useLingui()
  return (
    <div>
      <MinRatingSlider value={value} onChange={onChange} heading={false} />
      <PresetChips items={RATING_PRESETS.map((r) => ({ key: r, label: r === 0 ? t`Any` : `${r}+`, active: value === r, onClick: () => onChange(r) }))} />
    </div>
  )
}

function TermsValue({ rules, renderGenre }: { rules: CatalogueRule[]; renderGenre: (name: string) => string }) {
  const { t } = useLingui()
  const levels = useLevelLabels()
  const label = (term: CatalogueTerm) => (term.kind === 'genre' ? renderGenre(term.name) : term.name)

  const side = (terms: { term: CatalogueTerm; any: boolean }[]) => {
    const byName = new Map<string, { term: CatalogueTerm; any: boolean }>()
    for (const entry of terms) {
      const key = entry.term.name.toLowerCase()
      const seen = byName.get(key)
      if (!seen || (seen.term.kind === 'genre' && entry.term.kind === 'tag')) byName.set(key, { ...entry, any: seen?.any ?? entry.any })
    }
    return [...byName.values()]
  }
  const flat = (mode: (m: CatalogueRule['mode']) => boolean) =>
    rules.filter((r) => mode(r.mode)).flatMap((r) => r.terms.map((term, i) => ({ term, any: r.mode === 'any' && i > 0 })))
  const kept = side(flat((m) => m !== 'none'))
  const dropped = side(flat((m) => m === 'none'))

  const marks = (term: CatalogueTerm) => {
    if (term.kind !== 'tag') return null
    const level = levelOf(term)
    const spoken = [level === 'any' ? null : levels[level], term.subtags ? t`with subtags` : null].filter(Boolean).join(', ')
    return (
      <>
        <TierDot level={level} />
        {term.subtags && <IconSitemap size={12} aria-hidden className="filter-bar-term-mark" />}
        {spoken && <VisuallyHidden> ({spoken})</VisuallyHidden>}
      </>
    )
  }
  const excluded = dropped.map((d) => label(d.term)).join(', ')
  return (
    <>
      {kept.map(({ term, any }, i) => (
        <span key={`in:${term.kind}:${term.name}`} className="filter-bar-term">
          {i > 0 && (any ? ' / ' : ', ')}{label(term)}{marks(term)}
        </span>
      ))}
      {dropped.length > 0 && (
        <span>
          <span aria-hidden>
            {dropped.map(({ term }, i) => (
              <span key={`out:${term.kind}:${term.name}`} className="filter-bar-term">
                {i > 0 && ', '}
                <s className="filter-bar-excluded">{label(term)}</s>
                <TierDot level={term.kind === 'tag' ? levelOf(term) : 'any'} />
              </span>
            ))}
          </span>
          <VisuallyHidden>{t`not ${excluded}`}</VisuallyHidden>
        </span>
      )}
    </>
  )
}

export function useCatalogueFilterSlots(controls: CatalogueFilterControls, { creators = false }: { creators?: boolean } = {}): FilterSlot[] {
  const { t, i18n } = useLingui()
  const { me } = useAuth()
  const renderLabel = useLabel()
  const typeOptions = useTypeOptions()
  const statusOptions = useStatusOptions()
  const { terms, types, setTypes, statuses, setStatuses, years, setYears, chapters, setChapters, minRating, setMinRating, contentRatings, setContentRatings, credits, setCredits } = controls

  const contentRatingOptions = useMemo(
    () => allowedContentRatings(me?.maxContentRating).map((value) => {
      const visual = contentRatingVisual(value)
      return { value, label: renderLabel(CONTENT_RATING_LABELS[value]), color: visual ? statusColor(visual.color) : undefined }
    }),
    [me?.maxContentRating, renderLabel, i18n.locale],
  )
  const statusChips = useMemo(
    () => statusOptions.map((o) => ({ ...o, color: statusColor(seriesStatusVisual(STATUS_VISUAL[o.value] ?? '').color) })),
    [statusOptions],
  )
  const labelsOf = (options: { value: string; label: string }[], values: string[]) => values.map((v) => options.find((o) => o.value === v)?.label ?? v).join(', ')
  const rules = liveRules(terms.state)
  const thisYear = YEAR_MAX - 1
  const chaptersSet = chapters[0] > CHAPTER_MIN || chapters[1] < CHAPTER_MAX
  const yearsSet = years[0] > YEAR_MIN || years[1] < YEAR_MAX
  const chapterMax = chapters[1] >= CHAPTER_MAX ? `${CHAPTER_MAX}+` : `${chapters[1]}`

  const slots: FilterSlot[] = [
    { id: 'terms', icon: IconTag, label: t`Genres`, title: t`Genres and tags`, value: rules.length > 0 ? <GenreTermsValue rules={rules} /> : null, width: 560, onClear: () => terms.setState({ ...terms.state, genres: {}, tagsIn: [], tagsOut: [], rules: [] }), editor: <TermFilters controls={terms} heading={false} /> },
  ]
  if (creators) {
    slots.push({ id: 'credits', icon: IconUsers, label: t`Creators`, value: credits.length > 0 ? credits.map((c) => c.name).join(', ') : null, width: 380, onClear: () => setCredits([]), editor: <CreditPicker value={credits} onChange={setCredits} /> })
  }
  slots.push(
    { id: 'types', icon: IconBook, label: t`Type`, value: types.length > 0 ? labelsOf(typeOptions, types) : null, onClear: () => setTypes([]), editor: <ToggleChips label={t`Type`} options={typeOptions} value={types} onChange={setTypes} /> },
    { id: 'statuses', icon: IconActivity, label: t`Status`, value: statuses.length > 0 ? labelsOf(statusOptions, statuses) : null, onClear: () => setStatuses([]), editor: <ToggleChips label={t`Status`} options={statusChips} value={statuses} onChange={setStatuses} /> },
    { id: 'content', icon: IconShield, label: t`Content`, title: t`Content rating`, value: contentRatings.length > 0 ? labelsOf(contentRatingOptions, contentRatings) : null, onClear: () => setContentRatings([]), editor: <ToggleChips label={t`Content rating`} options={contentRatingOptions} value={contentRatings} onChange={setContentRatings} /> },
    {
      id: 'chapters', icon: IconRuler, label: t`Chapters`, value: chaptersSet ? `${chapters[0]}–${chapterMax}` : null, onClear: () => setChapters([CHAPTER_MIN, CHAPTER_MAX]),
      editor: <RangeEditor min={CHAPTER_MIN} max={CHAPTER_MAX} step={5} value={chapters} onChange={setChapters} fromLabel={t`Fewest chapters`} toLabel={t`Most chapters`} presets={[{ label: t`Under 50`, value: [CHAPTER_MIN, 50] }, { label: t`50 to 200`, value: [50, 200] }, { label: t`Over 200`, value: [200, CHAPTER_MAX] }]} />,
    },
    {
      id: 'years', icon: IconCalendar, label: t`Year`, value: yearsSet ? `${years[0]}–${years[1]}` : null, onClear: () => setYears([YEAR_MIN, YEAR_MAX]),
      editor: <RangeEditor min={YEAR_MIN} max={YEAR_MAX} value={years} onChange={setYears} fromLabel={t`Earliest year`} toLabel={t`Latest year`} presets={[{ label: t`Last 5 years`, value: [thisYear - 4, YEAR_MAX] }, { label: t`Last 10 years`, value: [thisYear - 9, YEAR_MAX] }, { label: t`2000s`, value: [2000, 2009] }, { label: t`Before 2000`, value: [YEAR_MIN, 1999] }]} />,
    },
    { id: 'rating', icon: IconStar, label: t`Rating`, title: t`Minimum rating`, value: minRating > 0 ? `${formatFixedDecimal(minRating, 1)}+` : null, onClear: () => setMinRating(0), editor: <RatingEditor value={minRating} onChange={setMinRating} /> },
  )
  return slots
}

function GenreTermsValue({ rules }: { rules: CatalogueRule[] }) {
  const genres = useGenreOptions()
  return <TermsValue rules={rules} renderGenre={(name) => genres.find((g) => g.value.toLowerCase() === name.toLowerCase())?.label ?? name} />
}

export interface SeedPick { id: string; title: string; cover: string | null }

export function SeedThumb({ url }: { url: string | null }) {
  return url ? <img className="seed-thumb" src={url} alt="" loading="lazy" /> : <span className="seed-thumb" aria-hidden />
}

export function SeedPicker({ value, labels, covers, onPick, onRemove }: { value: string[]; labels: Record<string, string>; covers: Record<string, string | null>; onPick: (pick: SeedPick) => void; onRemove: (id: string) => void }) {
  const { t } = useLingui()
  const [query, setQuery] = useState('')
  const [debounced] = useDebouncedValue(query, 300)
  const { data: library } = useSeries()
  const { data: found } = useMetadataSearch(debounced)
  const coverFor = useLibraryCoverLookup()
  const q = query.trim().toLowerCase()

  const rows = useMemo(() => {
    const picked: SeedPick[] = value.map((id) => ({ id, title: labels[id] ?? id, cover: coverFor(id) ?? covers[id] ?? null }))
    const typed = q.length >= 2
    const seen = new Set(value)
    const more: SeedPick[] = []
    for (const s of library ?? []) {
      if (more.length >= (typed ? 6 : 8)) break
      if (s.mangaBakaId == null) continue
      const id = String(s.mangaBakaId)
      if (seen.has(id) || (typed && !s.displayTitle.toLowerCase().includes(q))) continue
      seen.add(id)
      more.push({ id, title: s.displayTitle, cover: coverFor(id) })
    }
    for (const r of typed ? (found ?? []) : []) {
      if (more.length >= 10) break
      if (seen.has(r.providerId)) continue
      seen.add(r.providerId)
      more.push({ id: r.providerId, title: r.title, cover: coverFor(r.providerId) ?? r.coverUrl })
    }
    return [...picked, ...more]
  }, [value, labels, covers, coverFor, q, library, found])

  return (
    <div className="seed-picker">
      <TextInput size="xs" data-autofocus leftSection={<IconSearch size={16} />} placeholder={t`Search series`} aria-label={t`Search series`} value={query} onChange={(e) => setQuery(e.currentTarget.value)} />
      {rows.length > 0 && (
        <div className="seed-list">
          {rows.map((row) => {
            const on = value.includes(row.id)
            return (
              <UnstyledButton key={row.id} className="seed-row" data-on={on || undefined} aria-pressed={on} onClick={() => (on ? onRemove(row.id) : onPick(row))}>
                <SeedThumb url={row.cover} />
                <span className="seed-row-title">{row.title}</span>
                {on ? <IconCheck size={16} aria-hidden /> : <IconPlus size={16} aria-hidden />}
              </UnstyledButton>
            )
          })}
        </div>
      )}
      {value.length === 0 && <div className="filter-bar-hint"><Trans>With no series picked, your whole library is used.</Trans></div>}
    </div>
  )
}
