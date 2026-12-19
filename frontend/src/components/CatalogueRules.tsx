import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode, type RefObject } from 'react'
import { ActionIcon, Button, Group, Loader, Menu, SegmentedControl, Select, Stack, Text, TextInput, UnstyledButton } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { IconChevronRight, IconEyeOff, IconListTree, IconMinus, IconPlus, IconSearch, IconSitemap, IconTrash, IconX } from '../lib/icons'
import { usePageState } from '../lib/pageState'
import { useDiscoverCount, useHiddenContent, useRecommendationTags, useSaveHiddenContent, useTagLevels, type CatalogueRule, type CatalogueTerm, type RecommendationFilters, type RuleMode, type TagOption } from '../api/hooks'
import { rankTagMatches } from '../lib/tagTree'
import { formatNumber } from '../format'
import { useGlossaryOptions } from '../lib/glossary/useGlossary'
import { DrillBack, DrillChoices, type DrillChoice } from './ui/DrillPanel'
import { DrillPanes } from './ui/DrillPanes'
import { DrillSwitch } from './ui/DrillControls'
import { EmptyState } from './ui/EmptyState'
import { Tooltip } from './ui/Tooltip'
import { useGenreOptions } from './CatalogueFilters'
import { TagBrowserModal } from './TagBrowserModal'
import { GlossaryCard } from './glossary/Glossary'
import { glossName } from './glossary/glossName'

type GenreState = 'include' | 'exclude'
type TermGroup = 'in' | 'out' | number
export type TermLevel = 'any' | 'defining' | 'core'

export interface TermFilterState {
  view: 'simple' | 'rules'
  genres: Record<string, GenreState>
  tagsIn: CatalogueTerm[]
  tagMode: 'all' | 'any'
  tagsOut: CatalogueTerm[]
  rules: CatalogueRule[]
}

const EMPTY: TermFilterState = { view: 'simple', genres: {}, tagsIn: [], tagMode: 'all', tagsOut: [], rules: [] }
const LEVELS: TermLevel[] = ['any', 'defining', 'core']
const RESULT_LIMIT = 8
const genreTerm = (name: string): CatalogueTerm => ({ kind: 'genre', name })
const tagTerm = (name: string): CatalogueTerm => ({ kind: 'tag', name })
const termKey = (group: TermGroup, name: string) => `${group}:${name.toLowerCase()}`
const sameName = (a: string, b: string) => a.toLowerCase() === b.toLowerCase()
const without = (list: CatalogueTerm[], taken: CatalogueTerm[]) =>
  list.filter((term) => !(term.kind === 'tag' && taken.some((t) => t.kind === 'tag' && sameName(t.name, term.name))))

function compileSimple(s: TermFilterState): CatalogueRule[] {
  const rules: CatalogueRule[] = []
  const genresIn = Object.keys(s.genres).filter((g) => s.genres[g] === 'include')
  const genresOut = Object.keys(s.genres).filter((g) => s.genres[g] === 'exclude')
  if (genresIn.length) rules.push({ mode: 'all', terms: genresIn.map(genreTerm) })
  if (s.tagsIn.length) rules.push({ mode: s.tagMode, terms: s.tagsIn })
  if (genresOut.length || s.tagsOut.length) rules.push({ mode: 'none', terms: [...genresOut.map(genreTerm), ...s.tagsOut] })
  return rules
}

function toSimple(rules: CatalogueRule[]): Omit<TermFilterState, 'view' | 'rules'> | null {
  const out = { genres: {} as Record<string, GenreState>, tagsIn: [] as CatalogueTerm[], tagMode: 'all' as 'all' | 'any', tagsOut: [] as CatalogueTerm[] }
  let genreRule = false, tagRule = false, noneRule = false
  for (const rule of rules) {
    if (!rule.terms.length) continue
    const kinds = new Set(rule.terms.map((t) => t.kind))
    if (rule.mode === 'none') {
      if (noneRule) return null
      noneRule = true
      for (const t of rule.terms) if (t.kind === 'genre') out.genres[t.name] = 'exclude'; else out.tagsOut.push(t)
    } else if (kinds.size === 1 && kinds.has('genre') && rule.mode === 'all') {
      if (genreRule) return null
      genreRule = true
      for (const t of rule.terms) out.genres[t.name] = 'include'
    } else if (kinds.size === 1 && kinds.has('tag')) {
      if (tagRule) return null
      tagRule = true
      out.tagsIn = rule.terms
      out.tagMode = rule.mode
    } else return null
  }
  return out
}

function fromFilters(f: RecommendationFilters | undefined | null): TermFilterState {
  if (!f) return EMPTY
  const rules: CatalogueRule[] = []
  if (f.genres?.length) rules.push({ mode: 'all', terms: f.genres.map(genreTerm) })
  if (f.tags?.length) rules.push({ mode: 'all', terms: f.tags.map(tagTerm) })
  rules.push(...(f.rules ?? []))
  const simple = toSimple(rules)
  return simple ? { ...EMPTY, ...simple, view: 'simple' } : { ...EMPTY, view: 'rules', rules }
}

export function normalizeTerms(f: RecommendationFilters): RecommendationFilters {
  const rest = { ...f }
  delete rest.genres
  delete rest.tags
  delete rest.rules
  const rules = liveRules(fromFilters(f))
  return rules.length ? { ...rest, rules } : rest
}

export function liveRules(s: TermFilterState): CatalogueRule[] {
  return (s.view === 'simple' ? compileSimple(s) : s.rules).filter((r) => r.terms.length > 0)
}

export function useTermFilters(key: string | null, initial?: RecommendationFilters) {
  const [state, setState] = usePageState<TermFilterState>(key, () => fromFilters(initial))
  const rules = liveRules(state)
  const reset = useCallback(() => setState(EMPTY), [setState])
  const hydrate = useCallback((f: RecommendationFilters) => setState(fromFilters(f)), [setState])
  return {
    state,
    setState,
    rules,
    isCustomized: rules.length > 0,
    build: (): Pick<RecommendationFilters, 'rules'> => (rules.length ? { rules } : {}),
    reset,
    hydrate,
  }
}

export type TermFilterControls = Pick<ReturnType<typeof useTermFilters>, 'state' | 'setState'>

function useModeLabels(): Record<RuleMode, string> {
  const { t } = useLingui()
  return { all: t`Has all of`, any: t`Has any of`, none: t`Has none of` }
}

export function levelOf(term: CatalogueTerm): TermLevel {
  if (term.level === 'core') return 'core'
  return term.level === 'defining' || term.central ? 'defining' : 'any'
}

function withLevel(term: CatalogueTerm, level: TermLevel): CatalogueTerm {
  const rest = { ...term }
  delete rest.central
  delete rest.level
  return level === 'any' ? rest : { ...rest, level }
}

export function useLevelLabels(): Record<TermLevel, string> {
  const { t } = useLingui()
  return { any: t({ message: 'Any', context: 'tag strength' }), defining: t`Defining`, core: t`Core` }
}

export function TierDot({ level }: { level: TermLevel }) {
  return level === 'any' ? null : <span className="term-tier-dot" data-level={level} aria-hidden />
}

export const TermPageNest = createContext<((open: boolean) => void) | null>(null)

function useTermPage(nested: boolean) {
  const [open, setOpen] = useState<{ group: TermGroup; name: string } | null>(null)
  const containerRef = useRef<HTMLDivElement>(null)
  const backRef = useRef<HTMLButtonElement>(null)
  const from = useRef<string | null>(null)
  const nest = useContext(TermPageNest)
  const key = open ? termKey(open.group, open.name) : null

  useEffect(() => { if (nested) nest?.(key != null) }, [key, nest, nested])
  useEffect(() => () => { if (nested) nest?.(false) }, [nest, nested])
  useEffect(() => {
    if (key) backRef.current?.focus({ preventScroll: true })
    else if (from.current) {
      const root = containerRef.current
      ;(root?.querySelector<HTMLElement>(`[data-term-open="${CSS.escape(from.current)}"]`) ?? root?.querySelector<HTMLElement>('.term-search input'))?.focus({ preventScroll: true })
    }
  }, [key])

  return {
    open,
    key,
    containerRef,
    backRef,
    show: (group: TermGroup, name: string) => { from.current = termKey(group, name); setOpen({ group, name }) },
    move: (group: TermGroup) => { if (!open) return; from.current = termKey(group, open.name); setOpen({ ...open, group }) },
    close: () => setOpen(null),
  }
}

function TermPages({ pageKey, containerRef, main, tagPage }: { pageKey: string | null; containerRef: RefObject<HTMLDivElement | null>; main: ReactNode; tagPage: ReactNode }) {
  return (
    <div ref={containerRef}>
      <DrillPanes page={pageKey ?? ''} depth={pageKey ? 1 : 0} bleed={4}>
        {pageKey ? tagPage : main}
      </DrillPanes>
    </div>
  )
}

export function TermFilters({ controls, heading = true }: { controls: TermFilterControls; heading?: boolean }) {
  const { t } = useLingui()
  const { state, setState } = controls
  const simpleShape = state.view === 'rules' ? toSimple(state.rules) : null
  const canSimplify = state.view === 'simple' || simpleShape != null
  const page = useTermPage(true)

  const switchView = (view: string) => {
    if (view === state.view) return
    if (view === 'rules') setState({ ...state, view: 'rules', rules: compileSimple(state) })
    else if (simpleShape) setState({ ...EMPTY, ...simpleShape, view: 'simple' })
  }

  const termsOf = (g: TermGroup) => (g === 'in' ? state.tagsIn : g === 'out' ? state.tagsOut : (state.rules[g]?.terms ?? []))
  const withTerms = (g: TermGroup, terms: CatalogueTerm[]): TermFilterState =>
    g === 'in' ? { ...state, tagsIn: terms } : g === 'out' ? { ...state, tagsOut: terms } : { ...state, rules: state.rules.map((r, i) => (i === g ? { ...r, terms } : r)) }

  const opened = page.open
  const openTerm = opened ? termsOf(opened.group).find((term) => term.kind === 'tag' && sameName(term.name, opened.name)) : undefined
  if (opened && !openTerm) page.close()

  let tagPage: ReactNode = null
  if (opened && openTerm) {
    const group = opened.group
    const terms = termsOf(group)
    const tone = group === 'out' || (typeof group === 'number' && state.rules[group]?.mode === 'none') ? 'exclude' : 'include'
    const flipTo = group === 'in' ? 'out' : group === 'out' ? 'in' : null
    tagPage = (
      <TagPage
        backRef={page.backRef}
        term={openTerm}
        tone={tone}
        allowHide
        onBack={page.close}
        onChange={(next) => setState(withTerms(group, terms.map((x) => (x === openTerm ? next : x))))}
        onRemove={() => { setState(withTerms(group, terms.filter((x) => x !== openTerm))); page.close() }}
        onFlip={flipTo ? () => {
          const moved = withTerms(group, terms.filter((x) => x !== openTerm))
          const target = flipTo === 'in' ? 'tagsIn' : 'tagsOut'
          const others = moved[target].filter((x) => !(x.kind === 'tag' && sameName(x.name, openTerm.name)))
          setState({ ...moved, [target]: [...others, openTerm] })
          page.move(flipTo)
        } : undefined}
      />
    )
  }

  const main = (
    <Stack gap="sm">
      <Group justify={heading ? 'space-between' : 'flex-end'} wrap="nowrap">
        {heading && <Text size="sm" fw={500}><Trans>Genres and tags</Trans></Text>}
        <Tooltip label={t`These rules need the rules view. Remove some to switch back.`} disabled={canSimplify}>
          <SegmentedControl
            aria-label={t`Rule editor view`}
            size="xs"
            value={state.view}
            onChange={switchView}
            data={[{ value: 'simple', label: t`Simple`, disabled: !canSimplify }, { value: 'rules', label: t`Rules` }]}
          />
        </Tooltip>
      </Group>
      {state.view === 'simple'
        ? <SimpleTerms state={state} setState={setState} onOpen={page.show} />
        : <RuleBuilder rules={state.rules} onChange={(rules) => setState({ ...state, rules })} onOpen={page.show} />}
    </Stack>
  )

  return <TermPages pageKey={openTerm ? page.key : null} containerRef={page.containerRef} main={main} tagPage={tagPage} />
}

function SimpleTerms({ state, setState, onOpen }: TermFilterControls & { onOpen: (group: 'in' | 'out', name: string) => void }) {
  const { t } = useLingui()
  const curated = useGenreOptions()
  const tagInfo = useTagInfo()
  const genreOptions = useMemo(() => {
    const known = new Set(curated.map((o) => o.value.toLowerCase()))
    return [...curated, ...Object.keys(state.genres).filter((n) => !known.has(n.toLowerCase())).map((n) => ({ value: n, label: n }))]
  }, [curated, state.genres])

  const indexIn = (list: CatalogueTerm[], name: string) => list.findIndex((x) => x.kind === 'tag' && sameName(x.name, name))
  const chipState = (name: string): GenreState | undefined =>
    state.genres[name] ?? (indexIn(state.tagsIn, name) >= 0 ? 'include' : indexIn(state.tagsOut, name) >= 0 ? 'exclude' : undefined)

  const cycle = (name: string) => {
    const linked = state.genres[name] === undefined ? tagInfo.get(name) : undefined
    if (linked) {
      const inAt = indexIn(state.tagsIn, name)
      const outAt = indexIn(state.tagsOut, name)
      if (inAt >= 0) setState({ ...state, tagsIn: state.tagsIn.filter((_, i) => i !== inAt), tagsOut: [...state.tagsOut, state.tagsIn[inAt]] })
      else if (outAt >= 0) setState({ ...state, tagsOut: state.tagsOut.filter((_, i) => i !== outAt) })
      else setState({ ...state, tagsIn: [...state.tagsIn, { kind: 'tag', name: linked.option.name, level: 'defining' }] })
      return
    }
    const next = { ...state.genres }
    if (next[name] === undefined) next[name] = 'include'
    else if (next[name] === 'include') next[name] = 'exclude'
    else delete next[name]
    setState({ ...state, genres: next })
  }

  return (
    <Stack gap="sm">
      <div>
        <Text size="xs" c="var(--ink-3)" mb={6}><Trans>Click a genre once to require it, twice to exclude it.</Trans></Text>
        <div className="tag-chips">
          {genreOptions.map(({ value, label }) => {
            const mode = chipState(value)
            return (
              <button
                key={value}
                type="button"
                className="tag-chip term-chip"
                data-interactive
                data-state={mode}
                aria-pressed={Boolean(mode)}
                aria-label={mode === 'include' ? t`${label}: required` : mode === 'exclude' ? t`${label}: excluded` : label}
                onClick={() => cycle(value)}
              >
                <span className="tag-chip-body">{mode === 'include' ? '+ ' : mode === 'exclude' ? '− ' : ''}{label}</span>
              </button>
            )
          })}
        </div>
      </div>
      <div>
        <Text component="div" size="sm" fw={600} mb={6}><Trans>Tags</Trans></Text>
        <TermSearch
          kinds={['tag']}
          value={[...state.tagsIn, ...state.tagsOut]}
          allowExclude
          onPick={(term, tone) => setState(tone === 'exclude' ? { ...state, tagsOut: [...state.tagsOut, term] } : { ...state, tagsIn: [...state.tagsIn, term] })}
          browse={[
            { tone: 'include', value: state.tagsIn, onChange: (tagsIn) => setState({ ...state, tagsIn, tagsOut: without(state.tagsOut, tagsIn) }) },
            { tone: 'exclude', value: state.tagsOut, onChange: (tagsOut) => setState({ ...state, tagsOut, tagsIn: without(state.tagsIn, tagsOut) }) },
          ]}
        />
      </div>
      {state.tagsIn.length > 0 && (
        <div>
          <Group className="term-section-head" justify="space-between" wrap="nowrap">
            <Text component="div" size="sm" fw={600}>
              <Trans>Include</Trans>
              <span className="term-section-count">{formatNumber(state.tagsIn.length)}</span>
            </Text>
            {state.tagsIn.length > 1 && (
              <SegmentedControl
                aria-label={t`Series need all of these tags, or any one`}
                size="xs"
                value={state.tagMode}
                onChange={(v) => setState({ ...state, tagMode: v as 'all' | 'any' })}
                data={[{ value: 'all', label: t`All` }, { value: 'any', label: t`Any` }]}
              />
            )}
          </Group>
          <TermRows group="in" tone="include" terms={state.tagsIn} markGenres onChange={(tagsIn) => setState({ ...state, tagsIn })} onOpen={(name) => onOpen('in', name)} />
        </div>
      )}
      {state.tagsOut.length > 0 && (
        <div>
          <Group className="term-section-head" wrap="nowrap">
            <Text component="div" size="sm" fw={600}>
              <Trans>Exclude</Trans>
              <span className="term-section-count">{formatNumber(state.tagsOut.length)}</span>
            </Text>
          </Group>
          <TermRows group="out" tone="exclude" terms={state.tagsOut} markGenres onChange={(tagsOut) => setState({ ...state, tagsOut })} onOpen={(name) => onOpen('out', name)} />
        </div>
      )}
    </Stack>
  )
}

function RuleBuilder({ rules, onChange, onOpen }: { rules: CatalogueRule[]; onChange: (rules: CatalogueRule[]) => void; onOpen: (group: number, name: string) => void }) {
  const { t } = useLingui()
  const modes = useModeLabels()
  const update = (i: number, rule: CatalogueRule) => onChange(rules.map((r, j) => (j === i ? rule : r)))
  const rowKeys = useRef<number[]>([])
  const nextKey = useRef(0)
  while (rowKeys.current.length < rules.length) rowKeys.current.push(nextKey.current++)
  rowKeys.current.length = rules.length

  return (
    <Stack gap="xs" className="rule-rows">
      {rules.length === 0 && <EmptyState compact mood="asleep" title={t`No rules yet`} description={t`A series has to pass every rule.`} />}
      {rules.map((rule, i) => (
        <div key={rowKeys.current[i]} className="rule-row">
          <Select
            className="rule-row-mode"
            size="sm"
            allowDeselect={false}
            value={rule.mode}
            onChange={(v) => update(i, { ...rule, mode: (v as RuleMode) ?? 'all' })}
            data={(['all', 'any', 'none'] as const).map((value) => ({ value, label: modes[value] }))}
            aria-label={t`Rule type`}
          />
          <div className="rule-row-terms">
            <TermPicker kinds={['genre', 'tag']} tone={rule.mode === 'none' ? 'exclude' : 'include'} value={rule.terms} onChange={(terms) => update(i, { ...rule, terms })} group={i} onOpen={(name) => onOpen(i, name)} />
          </div>
          <ActionIcon
            className="rule-row-remove"
            variant="subtle"
            color="var(--danger)"
            size="lg"
            aria-label={t`Remove rule`}
            onClick={() => { rowKeys.current.splice(i, 1); onChange(rules.filter((_, j) => j !== i)) }}
          >
            <IconTrash size={16} />
          </ActionIcon>
        </div>
      ))}
      <Group>
        <Button size="xs" variant="default" leftSection={<IconPlus size={16} />} onClick={() => onChange([...rules, { mode: rules.length === 0 ? 'all' : 'any', terms: [] }])}>
          <Trans>Add rule</Trans>
        </Button>
      </Group>
    </Stack>
  )
}

export function TermPicker({
  label,
  kinds,
  tone,
  value,
  onChange,
  placeholder,
  allowHide = true,
  group = 0,
  onOpen,
}: {
  label?: ReactNode
  kinds: ('genre' | 'tag')[]
  tone: 'include' | 'exclude'
  value: CatalogueTerm[]
  onChange: (terms: CatalogueTerm[]) => void
  placeholder?: string
  allowHide?: boolean
  group?: number
  onOpen?: (name: string) => void
}) {
  const page = useTermPage(false)
  const main = (
    <Stack gap={6}>
      {label && <Text component="div" size="sm" fw={600}>{label}</Text>}
      <TermSearch kinds={kinds} value={value} placeholder={placeholder} tone={tone} onPick={(term) => onChange([...value, term])} browse={[{ tone, value, onChange }]} />
      {value.length > 0 && <TermRows group={group} tone={tone} terms={value} onChange={onChange} onOpen={onOpen ?? ((name) => page.show(group, name))} />}
    </Stack>
  )
  if (onOpen) return main

  const opened = page.open
  const openTerm = opened ? value.find((x) => x.kind === 'tag' && sameName(x.name, opened.name)) : undefined
  if (opened && !openTerm) page.close()

  return (
    <TermPages
      pageKey={openTerm ? page.key : null}
      containerRef={page.containerRef}
      main={main}
      tagPage={openTerm && (
        <TagPage
          backRef={page.backRef}
          term={openTerm}
          tone={tone}
          allowHide={allowHide}
          onBack={page.close}
          onChange={(next) => onChange(value.map((x) => (x === openTerm ? next : x)))}
          onRemove={() => { onChange(value.filter((x) => x !== openTerm)); page.close() }}
        />
      )}
    />
  )
}

interface SearchResult { term: CatalogueTerm; label: string; path?: string; count?: number }
interface BrowseTarget { tone: 'include' | 'exclude'; value: CatalogueTerm[]; onChange: (terms: CatalogueTerm[]) => void }

function TermSearch({
  kinds,
  value,
  onPick,
  tone = 'include',
  allowExclude = false,
  placeholder,
  browse,
}: {
  kinds: ('genre' | 'tag')[]
  value: CatalogueTerm[]
  onPick: (term: CatalogueTerm, tone: 'include' | 'exclude') => void
  tone?: 'include' | 'exclude'
  allowExclude?: boolean
  placeholder?: string
  browse: BrowseTarget[]
}) {
  const { t } = useLingui()
  const fieldName = kinds.includes('genre') ? t`Search genres and tags` : t`Search tags`
  const [search, setSearch] = useState('')
  const [browsing, setBrowsing] = useState<BrowseTarget['tone'] | null>(null)
  const browseTarget = browse.find((b) => b.tone === browsing) ?? browse[0]
  const inputRef = useRef<HTMLInputElement>(null)
  const listRef = useRef<HTMLUListElement>(null)
  const { data: tagOptions, isLoading, isError } = useRecommendationTags()
  const genreOptions = useGenreOptions()
  const canBrowse = kinds.includes('tag')

  const picked = useMemo(() => new Set(value.map((x) => `${x.kind}:${x.name.toLowerCase()}`)), [value])
  const needle = search.trim().toLowerCase()
  const results = useMemo(() => {
    if (!needle) return []
    const out: SearchResult[] = []
    if (kinds.includes('genre')) {
      for (const g of genreOptions) {
        if (!picked.has(`genre:${g.value.toLowerCase()}`) && g.label.toLowerCase().includes(needle)) out.push({ term: genreTerm(g.value), label: g.label })
      }
    }
    if (kinds.includes('tag')) {
      const skip = (o: TagOption) => picked.has(`tag:${o.name.toLowerCase()}`)
      for (const o of rankTagMatches(tagOptions ?? [], needle, RESULT_LIMIT, skip).items) {
        out.push({ term: tagTerm(o.name), label: o.name, path: o.path, count: o.count })
      }
    }
    return out.slice(0, RESULT_LIMIT)
  }, [needle, kinds, genreOptions, tagOptions, picked])
  const noTags = kinds.includes('tag') && !isLoading && !isError && (tagOptions?.length ?? 0) === 0

  const pick = (result: SearchResult, pickTone: 'include' | 'exclude') => {
    onPick(result.term, pickTone)
    setSearch('')
    inputRef.current?.focus()
  }
  const step = (from: number, by: number) => {
    const all = [...(listRef.current?.querySelectorAll<HTMLButtonElement>('[data-term-result]') ?? [])]
    const next = from + by
    if (next < 0) inputRef.current?.focus()
    else all[Math.min(next, all.length - 1)]?.focus()
  }

  return (
    <div className="term-search">
      <TextInput
        ref={inputRef}
        size="sm"
        value={search}
        aria-label={fieldName}
        placeholder={placeholder ?? fieldName}
        data-mantine-stop-propagation={search ? 'true' : undefined}
        leftSection={<IconSearch size={16} aria-hidden />}
        rightSectionPointerEvents="all"
        rightSection={!canBrowse ? undefined : browse.length > 1 ? (
          <Menu position="bottom-end" withinPortal>
            <Menu.Target>
              <ActionIcon variant="subtle" color="var(--neutral)" aria-label={t`Browse tags`}><IconListTree size={16} /></ActionIcon>
            </Menu.Target>
            <Menu.Dropdown>
              {browse.map((b) => (
                <Menu.Item key={b.tone} leftSection={b.tone === 'include' ? <IconPlus size={16} /> : <IconMinus size={16} />} onClick={() => setBrowsing(b.tone)}>
                  {b.tone === 'include' ? t`Browse tags to include` : t`Browse tags to exclude`}
                </Menu.Item>
              ))}
            </Menu.Dropdown>
          </Menu>
        ) : (
          <Tooltip label={t`Browse tags`} openDelay={300}>
            <ActionIcon variant="subtle" color="var(--neutral)" aria-label={t`Browse tags`} onClick={() => setBrowsing(browse[0].tone)}>
              <IconListTree size={16} />
            </ActionIcon>
          </Tooltip>
        )}
        onChange={(e) => setSearch(e.currentTarget.value)}
        onKeyDown={(e) => {
          if (e.nativeEvent.isComposing) return
          if (e.key === 'ArrowDown' && results.length > 0) { e.preventDefault(); step(-1, 1) }
          else if (e.key === 'Enter' && results.length > 0) { e.preventDefault(); pick(results[0], allowExclude && e.shiftKey ? 'exclude' : tone) }
          else if (e.key === 'Escape' && search) { e.preventDefault(); setSearch('') }
        }}
      />
      {needle && (
        <div className="term-results">
          {results.length > 0 ? (
            <ul ref={listRef} aria-label={fieldName}>
              {results.map((result, i) => {
                const match = result.label
                return (
                  <li key={`${result.term.kind}:${result.term.name}`} className="term-result" data-first={i === 0 || undefined}>
                    <UnstyledButton
                      className="term-result-main"
                      data-term-result=""
                      aria-label={tone === 'exclude' ? t`Exclude ${match}` : t`Include ${match}`}
                      onClick={() => pick(result, tone)}
                      onKeyDown={(e) => {
                        if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { e.preventDefault(); step(i, e.key === 'ArrowDown' ? 1 : -1) }
                        else if (e.key === 'Enter' && e.shiftKey && allowExclude) { e.preventDefault(); pick(result, 'exclude') }
                        else if (e.key === 'Escape') { e.preventDefault(); inputRef.current?.focus() }
                      }}
                    >
                      <span className="term-result-text">
                        <span className="term-result-name">{result.label}</span>
                        {result.path && <span className="term-result-path">{result.path}</span>}
                      </span>
                      {result.count != null && <span className="term-result-count">{formatNumber(result.count)}</span>}
                      {tone === 'exclude' ? <IconMinus size={16} className="term-result-exclude" aria-hidden /> : <IconPlus size={16} className="term-result-include" aria-hidden />}
                    </UnstyledButton>
                    {allowExclude && (
                      <ActionIcon variant="subtle" color="var(--danger)" tabIndex={-1} aria-label={t`Exclude ${match}`} onClick={() => pick(result, 'exclude')}>
                        <IconMinus size={16} />
                      </ActionIcon>
                    )}
                  </li>
                )
              })}
            </ul>
          ) : (
            <div className="term-results-empty">
              {isLoading && kinds.includes('tag')
                ? <span className="delayed-fallback" style={{ display: 'inline-flex' }}><Loader size="xs" /></span>
                : isError && kinds.includes('tag') && !kinds.includes('genre') ? t`Couldn't load tags`
                : noTags && !kinds.includes('genre') ? t`Tags appear once the recommendation index is built`
                : t`No matches`}
            </div>
          )}
        </div>
      )}
      {canBrowse && (
        <TagBrowserModal opened={browsing != null} onClose={() => setBrowsing(null)} kinds={kinds} tone={browseTarget.tone} value={browseTarget.value} onChange={browseTarget.onChange} />
      )}
    </div>
  )
}

function useTagInfo() {
  const { data } = useRecommendationTags()
  return useMemo(() => {
    const byName = new Map<string, TagOption>()
    const under = new Map<string, number>()
    for (const option of data ?? []) {
      byName.set(option.name.toLowerCase(), option)
      if (!option.path) continue
      const parts = option.path.split(' > ')
      for (let i = 1; i <= parts.length; i++) {
        const ancestor = parts.slice(0, i).join(' > ').toLowerCase()
        under.set(ancestor, (under.get(ancestor) ?? 0) + 1)
      }
    }
    return {
      get: (name: string) => {
        const option = byName.get(name.toLowerCase())
        if (!option) return undefined
        const full = option.path ? `${option.path} > ${option.name}` : option.name
        return { option, subtags: under.get(full.toLowerCase()) ?? 0 }
      },
    }
  }, [data])
}

function TermRows({ group, tone, terms, markGenres = false, onChange, onOpen }: { group: TermGroup; tone: 'include' | 'exclude'; terms: CatalogueTerm[]; markGenres?: boolean; onChange: (terms: CatalogueTerm[]) => void; onOpen: (name: string) => void }) {
  const tagInfo = useTagInfo()
  const genres = useGenreOptions()
  const genreNames = useMemo(() => new Set(genres.map((g) => g.value.toLowerCase())), [genres])
  return (
    <div className="term-rows">
      {terms.map((term, i) => (
        <TermRow
          key={`${term.kind}:${term.name}`}
          term={term}
          tone={tone}
          info={term.kind === 'tag' ? tagInfo.get(term.name) : undefined}
          genre={markGenres && term.kind === 'tag' && genreNames.has(term.name.toLowerCase())}
          openKey={termKey(group, term.name)}
          onChange={(next) => onChange(terms.map((v, j) => (j === i ? next : v)))}
          onRemove={() => onChange(terms.filter((_, j) => j !== i))}
          onOpen={() => onOpen(term.name)}
        />
      ))}
    </div>
  )
}

function TermRow({ term, tone, info, genre, openKey, onChange, onRemove, onOpen }: { term: CatalogueTerm; tone: 'include' | 'exclude'; info?: { option: TagOption; subtags: number }; genre: boolean; openKey: string; onChange: (term: CatalogueTerm) => void; onRemove: () => void; onOpen: () => void }) {
  const { t } = useLingui()
  const labels = useLevelLabels()
  const renderGenre = useGenreLabel()
  const isTag = term.kind === 'tag'
  const name = isTag ? term.name : renderGenre(term.name)
  const level = levelOf(term)
  const canSubtag = isTag && (info?.option.hasSubtags || term.subtags)

  return (
    <div className="term-row" data-kind={term.kind}>
      <div className="term-row-name">
        <span className="tag-chip term-chip term-row-chip" data-state={tone} title={info?.option.path ? `${info.option.path} > ${name}` : undefined}>
          <span className="tag-chip-body">{name}</span>
        </span>
        {genre && <span className="term-row-badge">{t`Genre`}</span>}
        {term.subtags && (info?.subtags ?? 0) > 0 && <span className="term-row-sub">+{formatNumber(info!.subtags)}</span>}
      </div>
      {isTag && (
        <>
          <SegmentedControl
            className="term-row-level"
            size="xs"
            aria-label={t`How strongly ${name} must apply`}
            value={level}
            onChange={(v) => onChange(withLevel(term, v as TermLevel))}
            data={LEVELS.map((value) => ({ value, label: <span className="term-level-name"><TierDot level={value} />{labels[value]}</span> }))}
          />
          <span className="term-row-value"><TierDot level={level} />{labels[level]}</span>
          {canSubtag ? (
            <Tooltip label={t`Include subtags`} openDelay={300}>
              <ActionIcon
                className="term-row-subtags"
                variant={term.subtags ? 'light' : 'subtle'}
                color={term.subtags ? 'var(--brand)' : 'var(--neutral)'}
                aria-pressed={!!term.subtags}
                aria-label={t`Include subtags of ${name}`}
                onClick={() => onChange({ ...term, subtags: !term.subtags })}
              >
                <IconSitemap size={16} />
              </ActionIcon>
            </Tooltip>
          ) : <span className="term-row-subtags term-row-spacer" aria-hidden />}
          <ActionIcon variant="subtle" color="var(--neutral)" data-term-open={openKey} aria-label={t`More options for ${name}`} onClick={onOpen}>
            <IconChevronRight size={16} />
          </ActionIcon>
        </>
      )}
      <ActionIcon className="term-row-remove" variant="subtle" color="var(--neutral)" aria-label={t`Remove ${name}`} onClick={onRemove}>
        <IconX size={16} />
      </ActionIcon>
    </div>
  )
}

function TagPage({ backRef, term, tone, allowHide, onBack, onChange, onRemove, onFlip }: { backRef: RefObject<HTMLButtonElement | null>; term: CatalogueTerm; tone: 'include' | 'exclude'; allowHide: boolean; onBack: () => void; onChange: (term: CatalogueTerm) => void; onRemove: () => void; onFlip?: () => void }) {
  const { t } = useLingui()
  const info = useTagInfo().get(term.name)
  const { data } = useTagLevels(term.name, !!term.subtags)
  const counts = data?.counts
  const hideEverywhere = useHideEverywhere()
  const name = term.name
  const subtags = info?.subtags ?? 0
  const glossary = glossName(name, useGlossaryOptions()).entries

  const choice = (value: TermLevel, label: string, count: number | undefined, hint?: string): DrillChoice => ({
    value,
    hint,
    label: (
      <span className="term-level-choice">
        <span className="term-level-name"><TierDot level={value} />{label}</span>
        {count != null && <span className="term-level-count">{formatNumber(count)}</span>}
      </span>
    ),
  })

  return (
    <div
      className="term-page"
      onFocus={(e) => e.target.setAttribute('data-mantine-stop-propagation', 'true')}
      onKeyDown={(e) => { if (e.key === 'Escape' && !e.defaultPrevented) { e.preventDefault(); onBack() } }}
    >
      <DrillBack
        ref={backRef}
        onBack={onBack}
        title={
          <span className="term-page-title">
            <span>{name}</span>
            {info?.option.path && <span className="term-page-path">{info.option.path.replaceAll(' > ', ' › ')}</span>}
          </span>
        }
      />
      {glossary.length > 0 && <div className="term-page-gloss"><GlossaryCard entries={glossary} /></div>}
      <DrillChoices
        label={t`Match series where this tag is`}
        heading={t`Match series where this tag is`}
        value={levelOf(term)}
        onPick={(v) => onChange(withLevel(term, v as TermLevel))}
        options={[
          choice('any', t`Any strength`, counts?.any, t`Includes series with no grade`),
          choice('defining', t`Defining or core`, counts?.defining),
          choice('core', t`Core`, counts?.core),
        ]}
      />
      <div className="term-page-sep" />
      {(info?.option.hasSubtags || term.subtags) && (
        <div className="term-page-switch">
          <DrillSwitch
            label={t`Include subtags`}
            hint={subtags > 0 ? <Plural value={subtags} one={`# tag under ${name}`} other={`# tags under ${name}`} /> : undefined}
            checked={!!term.subtags}
            onChange={(on) => onChange({ ...term, subtags: on })}
          />
        </div>
      )}
      {onFlip && (
        <UnstyledButton className="drill-row" onClick={onFlip}>
          {tone === 'include' ? <IconMinus size={16} className="drill-row-icon" aria-hidden /> : <IconPlus size={16} className="drill-row-icon" aria-hidden />}
          <span className="drill-row-label">{tone === 'include' ? t`Exclude instead` : t`Include instead`}</span>
        </UnstyledButton>
      )}
      <UnstyledButton className="drill-row" onClick={onRemove}>
        <IconX size={16} className="drill-row-icon" aria-hidden />
        <span className="drill-row-label">{t`Remove from filter`}</span>
      </UnstyledButton>
      {allowHide && (
        <>
          <div className="term-page-sep" />
          <UnstyledButton className="drill-row term-page-danger" disabled={!hideEverywhere.ready || hideEverywhere.isPending} onClick={() => hideEverywhere.hide({ kind: 'tag', name }, onRemove)}>
            <IconEyeOff size={16} className="drill-row-icon" aria-hidden />
            <span className="drill-row-label">{t`Hide everywhere on Discover`}</span>
          </UnstyledButton>
        </>
      )}
    </div>
  )
}

function useGenreLabel() {
  const options = useGenreOptions()
  return useCallback((name: string) => options.find((o) => o.value.toLowerCase() === name.toLowerCase())?.label ?? name, [options])
}

export function useHideEverywhere() {
  const { data } = useHiddenContent()
  const save = useSaveHiddenContent()
  return {
    isPending: save.isPending,
    ready: data !== undefined,
    hide: (term: CatalogueTerm, onSaved?: () => void) => {
      if (!data) return
      const current = data.terms ?? []
      if (current.some((c) => c.kind === term.kind && c.name.toLowerCase() === term.name.toLowerCase())) { onSaved?.(); return }
      save.mutate({ terms: [...current, term] }, { onSuccess: () => onSaved?.() })
    },
  }
}

export function useRuleChips() {
  const { t } = useLingui()
  const renderGenre = useGenreLabel()
  return useCallback(
    (rules: CatalogueRule[]) =>
      rules.map((rule) => {
        const names = rule.terms.map((term) => (term.kind === 'genre' ? renderGenre(term.name) : term.name)).join(rule.mode === 'any' ? ' / ' : ', ')
        return rule.mode === 'none' ? t`not ${names}` : names
      }),
    [renderGenre, t],
  )
}

export function FilterMatchCount({ filters, feed = 'Popular', genre }: { filters: RecommendationFilters; feed?: string; genre?: string | null }) {
  const [debounced] = useDebouncedValue(JSON.stringify(filters), 400)
  const request = useMemo(() => ({ feed, genre: genre ?? null, filters: JSON.parse(debounced) as RecommendationFilters }), [feed, genre, debounced])
  const { data, isFetching } = useDiscoverCount(request)
  if (data?.count == null) return isFetching ? <span className="delayed-fallback" style={{ display: 'inline-flex' }}><Loader size="xs" /></span> : null
  return (
    <Text size="sm" c="var(--ink-3)" style={{ opacity: isFetching ? 0.6 : 1 }}>
      <Plural value={data.count} one="# series matches" other="# series match" />
    </Text>
  )
}
