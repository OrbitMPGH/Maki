import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useState,
  type ReactNode,
  type RefObject,
} from 'react'
import { EmptyState } from './ui/EmptyState'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import {
  ActionIcon,
  Button,
  Group,
  Loader,
  Menu,
  SegmentedControl,
  Select,
  Stack,
  Text,
  TextInput,
  Tooltip,
  UnstyledButton,
} from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import {
  IconChevronRight,
  IconEyeOff,
  IconListTree,
  IconMinus,
  IconPlus,
  IconSearch,
  IconSitemap,
  IconTrash,
  IconX,
} from '../lib/icons'
import { usePageState } from '../lib/pageState'
import {
  useDiscoverCount,
  useHiddenContent,
  useRecommendationTags,
  useSaveHiddenContent,
  useTagLevels,
  type CatalogueRule,
  type CatalogueTerm,
  type RecommendationFilters,
  type RuleMode,
  type TagOption,
} from '../api/hooks'
import { DrillBack, DrillChoices, type DrillChoice } from './ui/DrillPanel'
import { DrillPanes } from './ui/DrillPanes'
import { DrillSwitch } from './ui/DrillControls'
import { useGenreOptions } from './CatalogueFilters'
import { TagBrowserModal } from './TagBrowserModal'
import { rankTagMatches } from '../lib/tagTree'
import { formatNumber } from '../format'
import { GlossaryCard } from './glossary/Glossary'
import { glossName } from './glossary/glossName'
import { useGlossaryOptions } from '../lib/glossary/useGlossary'

type GenreState = 'include' | 'exclude'

/**
 * Everything the genre and tag half of a filter panel holds. The simple view and the rules view
 * are two editors over one filter: the simple fields compile to at most three rules, and a rule
 * set that fits that shape reads back into them. `view` only says which editor is showing.
 */
export interface TermFilterState {
  view: 'simple' | 'rules'
  genres: Record<string, GenreState>
  tagsIn: CatalogueTerm[]
  tagMode: 'all' | 'any'
  tagsOut: CatalogueTerm[]
  rules: CatalogueRule[]
}

const EMPTY: TermFilterState = {
  view: 'simple',
  genres: {},
  tagsIn: [],
  tagMode: 'all',
  tagsOut: [],
  rules: [],
}

const genre = (name: string): CatalogueTerm => ({ kind: 'genre', name })
const tag = (name: string): CatalogueTerm => ({ kind: 'tag', name })

function compileSimple(s: TermFilterState): CatalogueRule[] {
  const rules: CatalogueRule[] = []
  const genresIn = Object.keys(s.genres).filter((g) => s.genres[g] === 'include')
  const genresOut = Object.keys(s.genres).filter((g) => s.genres[g] === 'exclude')
  if (genresIn.length) rules.push({ mode: 'all', terms: genresIn.map(genre) })
  if (s.tagsIn.length) rules.push({ mode: s.tagMode, terms: s.tagsIn })
  if (genresOut.length || s.tagsOut.length) {
    rules.push({ mode: 'none', terms: [...genresOut.map(genre), ...s.tagsOut] })
  }
  return rules
}

/**
 * The simple fields a rule set reads back into, or null when it needs the rules view: more than
 * one rule of a kind, a genre in an "any" rule, or genres and tags required together in one rule.
 */
function toSimple(rules: CatalogueRule[]): Omit<TermFilterState, 'view' | 'rules'> | null {
  const out = { genres: {} as Record<string, GenreState>, tagsIn: [] as CatalogueTerm[], tagMode: 'all' as 'all' | 'any', tagsOut: [] as CatalogueTerm[] }
  let genreRule = false
  let tagRule = false
  let noneRule = false
  for (const rule of rules) {
    if (rule.terms.length === 0) continue
    const kinds = new Set(rule.terms.map((term) => term.kind))
    if (rule.mode === 'none') {
      if (noneRule) return null
      noneRule = true
      for (const term of rule.terms) {
        if (term.kind === 'genre') out.genres[term.name] = 'exclude'
        else out.tagsOut.push(term)
      }
    } else if (kinds.size === 1 && kinds.has('genre') && rule.mode === 'all') {
      if (genreRule) return null
      genreRule = true
      for (const term of rule.terms) out.genres[term.name] = 'include'
    } else if (kinds.size === 1 && kinds.has('tag')) {
      if (tagRule) return null
      tagRule = true
      out.tagsIn = rule.terms
      out.tagMode = rule.mode
    } else {
      return null
    }
  }
  return out
}

/** Reads a stored or carried filter, legacy `genres`/`tags` lists included, into panel state. */
function fromFilters(f: RecommendationFilters | undefined | null): TermFilterState {
  if (!f) return EMPTY
  const rules: CatalogueRule[] = []
  if (f.genres?.length) rules.push({ mode: 'all', terms: f.genres.map(genre) })
  if (f.tags?.length) rules.push({ mode: 'all', terms: f.tags.map(tag) })
  rules.push(...(f.rules ?? []))
  const simple = toSimple(rules)
  return simple ? { ...EMPTY, ...simple, view: 'simple' } : { ...EMPTY, view: 'rules', rules }
}

/**
 * A stored or carried filter as the panel will rebuild it: legacy `genres`/`tags` lists folded
 * into rules. Applying this, not the raw spec, keeps live apply from seeing a change the moment it
 * hydrates, and keeps the server's pool key the same for both shapes.
 */
export function normalizeTerms(f: RecommendationFilters): RecommendationFilters {
  // eslint-disable-next-line @typescript-eslint/no-unused-vars
  const { genres, tags, rules: _rules, ...rest } = f
  const rules = liveRules(fromFilters(f))
  return rules.length ? { ...rest, rules } : rest
}

export function liveRules(s: TermFilterState): CatalogueRule[] {
  const rules = s.view === 'simple' ? compileSimple(s) : s.rules
  return rules.filter((rule) => rule.terms.length > 0)
}

/**
 * The genre and tag half of a filter panel. Kept apart from the sliders so the Recommended tab,
 * which owns its other controls itself, can use it too.
 *
 * @param key `usePageState` key, or null for a panel with nothing to remember.
 */
export function useTermFilters(key: string | null, initial?: RecommendationFilters) {
  const [state, setState] = usePageState<TermFilterState>(key, () => fromFilters(initial))

  const rules = liveRules(state)
  const isCustomized = rules.length > 0

  const build = (): Pick<RecommendationFilters, 'rules'> => (rules.length ? { rules } : {})

  const reset = useCallback(() => setState(EMPTY), [setState])
  const hydrate = useCallback((f: RecommendationFilters) => setState(fromFilters(f)), [setState])

  return { state, setState, rules, isCustomized, build, reset, hydrate }
}

export type TermFilterControls = Pick<ReturnType<typeof useTermFilters>, 'state' | 'setState'>

/** Localized mode names, shared by the rule rows and the summary. */
function useModeLabels(): Record<RuleMode, string> {
  const { t } = useLingui()
  return { all: t`Has all of`, any: t`Has any of`, none: t`Has none of` }
}

/** How strongly a series must carry a tag: any mention, defining or core, or core only. */
export type TermLevel = 'any' | 'defining' | 'core'

const LEVELS: TermLevel[] = ['any', 'defining', 'core']

/** A tag term's level, reading the older `central` flag as defining. */
export function levelOf(term: CatalogueTerm): TermLevel {
  if (term.level === 'core') return 'core'
  return term.level === 'defining' || term.central ? 'defining' : 'any'
}

function withLevel(term: CatalogueTerm, level: TermLevel): CatalogueTerm {
  // eslint-disable-next-line @typescript-eslint/no-unused-vars
  const { central: _central, level: _level, ...rest } = term
  return level === 'any' ? rest : { ...rest, level }
}

export function useLevelLabels(): Record<TermLevel, string> {
  const { t } = useLingui()
  return {
    any: t({ message: 'Any', context: 'tag strength' }),
    defining: t`Defining`,
    core: t`Core`,
  }
}

/** The level's colour, the one the series page's tag buckets use. Nothing for any mention. */
export function TierDot({ level }: { level: TermLevel }) {
  if (level === 'any') return null
  return <span className="term-tier-dot" data-level={level} aria-hidden />
}

/**
 * Set by a host that already shows the editor one page deep (the filter bar's "Add filter" list),
 * so it can hide its own back header while a tag page is open and the two read as one stack.
 */
export const TermPageNest = createContext<((open: boolean) => void) | null>(null)

/** Which list a picked term sits in: the simple view's include or exclude rows, or a rule. */
type TermGroup = 'in' | 'out' | number

const termKey = (group: TermGroup, name: string) => `${group}:${name.toLowerCase()}`
const sameName = (a: string, b: string) => a.toLowerCase() === b.toLowerCase()
/** `list` minus any tag also in `taken`: a tag sits in Include or Exclude, never both. */
const without = (list: CatalogueTerm[], taken: CatalogueTerm[]) =>
  list.filter((term) => !(term.kind === 'tag' && taken.some((t) => t.kind === 'tag' && sameName(t.name, term.name))))

/**
 * The open tag page, if any. Opening one moves focus to its back header; going back returns it to
 * the chevron that opened it. `nested` reports the page to a `TermPageNest` host.
 */
function useTermPage(nested: boolean) {
  const [open, setOpen] = useState<{ group: TermGroup; name: string } | null>(null)
  const containerRef = useRef<HTMLDivElement>(null)
  const backRef = useRef<HTMLButtonElement>(null)
  const from = useRef<string | null>(null)
  const nest = useContext(TermPageNest)
  const key = open ? termKey(open.group, open.name) : null

  useEffect(() => {
    if (nested) nest?.(key != null)
  }, [key, nest, nested])
  useEffect(() => () => {
    if (nested) nest?.(false)
  }, [nest, nested])
  useEffect(() => {
    if (key) {
      backRef.current?.focus({ preventScroll: true })
    } else if (from.current) {
      const root = containerRef.current
      // The row may be gone (removed or hidden from its page); the search field is the next stop.
      const target =
        root?.querySelector<HTMLElement>(`[data-term-open="${CSS.escape(from.current)}"]`) ??
        root?.querySelector<HTMLElement>('.term-search input')
      target?.focus({ preventScroll: true })
    }
  }, [key])

  return {
    open,
    key,
    containerRef,
    backRef,
    show: (group: TermGroup, name: string) => {
      from.current = termKey(group, name)
      setOpen({ group, name })
    },
    /** The open term moved to another list ("Exclude instead"); the page stays on it. */
    move: (group: TermGroup) => {
      if (!open) return
      from.current = termKey(group, open.name)
      setOpen({ ...open, group })
    },
    close: () => setOpen(null),
  }
}

/** The editor and, one page in, the open tag's page, sliding like every drill panel. */
function TermPages({
  pageKey,
  containerRef,
  main,
  tagPage,
}: {
  pageKey: string | null
  containerRef: RefObject<HTMLDivElement | null>
  main: ReactNode
  tagPage: ReactNode
}) {
  return (
    <div ref={containerRef}>
      <DrillPanes page={pageKey ?? ''} depth={pageKey ? 1 : 0} bleed={4}>
        {pageKey ? tagPage : main}
      </DrillPanes>
    </div>
  )
}

/**
 * The genre and tag editor: tri-state chips and the tag rows, or the rule builder, with a page per
 * picked tag for its strength, subtags and the rest. `heading` off drops the "Genres and tags"
 * label for a host that already titles the section.
 */
export function TermFilters({ controls, heading = true }: { controls: TermFilterControls; heading?: boolean }) {
  const { t } = useLingui()
  const { state, setState } = controls
  const simpleShape = state.view === 'rules' ? toSimple(state.rules) : null
  const canSimplify = state.view === 'simple' || simpleShape != null
  const page = useTermPage(true)

  const switchView = (view: string) => {
    if (view === state.view) return
    if (view === 'rules') {
      setState({ ...state, view: 'rules', rules: compileSimple(state) })
    } else if (simpleShape) {
      setState({ ...EMPTY, ...simpleShape, view: 'simple' })
    }
  }

  const termsOf = (group: TermGroup) =>
    group === 'in' ? state.tagsIn : group === 'out' ? state.tagsOut : (state.rules[group]?.terms ?? [])
  const withTerms = (group: TermGroup, terms: CatalogueTerm[]): TermFilterState =>
    group === 'in'
      ? { ...state, tagsIn: terms }
      : group === 'out'
        ? { ...state, tagsOut: terms }
        : { ...state, rules: state.rules.map((r, i) => (i === group ? { ...r, terms } : r)) }

  const opened = page.open
  const openTerm = opened
    ? termsOf(opened.group).find((term) => term.kind === 'tag' && sameName(term.name, opened.name))
    : undefined
  // Cleared from the header while its page was open: back to the editor.
  if (opened && !openTerm) page.close()

  let tagPage: ReactNode = null
  if (opened && openTerm) {
    const group = opened.group
    const terms = termsOf(group)
    const tone =
      group === 'out' || (typeof group === 'number' && state.rules[group]?.mode === 'none') ? 'exclude' : 'include'
    const flipTo = group === 'in' ? 'out' : group === 'out' ? 'in' : null
    tagPage = (
      <TagPage
        backRef={page.backRef}
        term={openTerm}
        tone={tone}
        allowHide
        onBack={page.close}
        onChange={(next) => setState(withTerms(group, terms.map((term) => (term === openTerm ? next : term))))}
        onRemove={() => {
          setState(withTerms(group, terms.filter((term) => term !== openTerm)))
          page.close()
        }}
        onFlip={
          flipTo
            ? () => {
                const moved = withTerms(group, terms.filter((term) => term !== openTerm))
                const target = flipTo === 'in' ? 'tagsIn' : 'tagsOut'
                // The other list may already hold the tag at another level; the moved one replaces it.
                const others = moved[target].filter((term) => !(term.kind === 'tag' && sameName(term.name, openTerm.name)))
                setState({ ...moved, [target]: [...others, openTerm] })
                page.move(flipTo)
              }
            : undefined
        }
      />
    )
  }

  const main = (
    <Stack gap="sm">
      <Group justify={heading ? 'space-between' : 'flex-end'} wrap="nowrap">
        {heading && (
          <Text size="sm" fw={500}>
            <Trans>Genres and tags</Trans>
          </Text>
        )}
        <Tooltip
          label={t`These rules need the rules view. Remove some to switch back.`}
          disabled={canSimplify}
          withArrow
        >
          <SegmentedControl
            aria-label={t`Rule editor view`}
            size="xs"
            value={state.view}
            onChange={switchView}
            data={[
              { value: 'simple', label: t`Simple`, disabled: !canSimplify },
              { value: 'rules', label: t`Rules` },
            ]}
          />
        </Tooltip>
      </Group>
      {state.view === 'simple' ? (
        <SimpleTerms state={state} setState={setState} onOpen={page.show} />
      ) : (
        <RuleBuilder
          rules={state.rules}
          onChange={(rules) => setState({ ...state, rules })}
          onOpen={page.show}
        />
      )}
    </Stack>
  )

  return <TermPages pageKey={openTerm ? page.key : null} containerRef={page.containerRef} main={main} tagPage={tagPage} />
}

function SimpleTerms({
  state,
  setState,
  onOpen,
}: TermFilterControls & { onOpen: (group: 'in' | 'out', name: string) => void }) {
  const { t } = useLingui()
  const curated = useGenreOptions()
  const tagInfo = useTagInfo()
  // A carried filter (the taste page, an old default) can name a genre outside the curated list.
  // It still has to be visible, or it would narrow the results with no chip to clear it.
  const genreOptions = useMemo(() => {
    const known = new Set(curated.map((o) => o.value.toLowerCase()))
    const extra = Object.keys(state.genres)
      .filter((name) => !known.has(name.toLowerCase()))
      .map((name) => ({ value: name, label: name }))
    return [...curated, ...extra]
  }, [curated, state.genres])

  const indexIn = (list: CatalogueTerm[], name: string) =>
    list.findIndex((term) => term.kind === 'tag' && sameName(term.name, name))

  const chipState = (name: string): GenreState | undefined =>
    state.genres[name] ??
    (indexIn(state.tagsIn, name) >= 0 ? 'include' : indexIn(state.tagsOut, name) >= 0 ? 'exclude' : undefined)

  // A genre that is also a tag is picked as that tag, at Defining, so one row carries both and
  // its level can widen or narrow it. A genre already set the old way keeps cycling as a genre.
  const cycle = (name: string) => {
    const linked = state.genres[name] === undefined ? tagInfo.get(name) : undefined
    if (linked) {
      const inAt = indexIn(state.tagsIn, name)
      const outAt = indexIn(state.tagsOut, name)
      if (inAt >= 0) {
        setState({
          ...state,
          tagsIn: state.tagsIn.filter((_, i) => i !== inAt),
          tagsOut: [...state.tagsOut, state.tagsIn[inAt]],
        })
      } else if (outAt >= 0) {
        setState({ ...state, tagsOut: state.tagsOut.filter((_, i) => i !== outAt) })
      } else {
        setState({ ...state, tagsIn: [...state.tagsIn, { kind: 'tag', name: linked.option.name, level: 'defining' }] })
      }
      return
    }
    const next = { ...state.genres }
    const current = next[name]
    if (current === undefined) next[name] = 'include'
    else if (current === 'include') next[name] = 'exclude'
    else delete next[name]
    setState({ ...state, genres: next })
  }

  return (
    <Stack gap="sm">
      <div>
        <Text size="xs" c="var(--ink-3)" mb={6}>
          <Trans>Click a genre once to require it, twice to exclude it.</Trans>
        </Text>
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
                aria-pressed={mode ? true : false}
                aria-label={
                  mode === 'include'
                    ? t`${label}: required`
                    : mode === 'exclude'
                      ? t`${label}: excluded`
                      : label
                }
                onClick={() => cycle(value)}
              >
                <span className="tag-chip-body">
                  {mode === 'include' ? '+ ' : mode === 'exclude' ? '− ' : ''}
                  {label}
                </span>
              </button>
            )
          })}
        </div>
      </div>
      <div>
        <Text component="div" size="sm" fw={600} mb={6}>
          <Trans>Tags</Trans>
        </Text>
        <TermSearch
          kinds={['tag']}
          value={[...state.tagsIn, ...state.tagsOut]}
          allowExclude
          onPick={(term, tone) =>
            setState(
              tone === 'exclude'
                ? { ...state, tagsOut: [...state.tagsOut, term] }
                : { ...state, tagsIn: [...state.tagsIn, term] },
            )
          }
          browse={[
            {
              tone: 'include',
              value: state.tagsIn,
              onChange: (tagsIn) => setState({ ...state, tagsIn, tagsOut: without(state.tagsOut, tagsIn) }),
            },
            {
              tone: 'exclude',
              value: state.tagsOut,
              onChange: (tagsOut) => setState({ ...state, tagsOut, tagsIn: without(state.tagsIn, tagsOut) }),
            },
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
                data={[
                  { value: 'all', label: t`All` },
                  { value: 'any', label: t`Any` },
                ]}
              />
            )}
          </Group>
          <TermRows
            group="in"
            tone="include"
            terms={state.tagsIn}
            markGenres
            onChange={(tagsIn) => setState({ ...state, tagsIn })}
            onOpen={(name) => onOpen('in', name)}
          />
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
          <TermRows
            group="out"
            tone="exclude"
            terms={state.tagsOut}
            markGenres
            onChange={(tagsOut) => setState({ ...state, tagsOut })}
            onOpen={(name) => onOpen('out', name)}
          />
        </div>
      )}
    </Stack>
  )
}

function RuleBuilder({
  rules,
  onChange,
  onOpen,
}: {
  rules: CatalogueRule[]
  onChange: (rules: CatalogueRule[]) => void
  onOpen: (group: number, name: string) => void
}) {
  const { t } = useLingui()
  const modes = useModeLabels()
  const update = (i: number, rule: CatalogueRule) =>
    onChange(rules.map((r, j) => (j === i ? rule : r)))

  // Rows have no id of their own; these keep a TermPicker's local state with its rule when an
  // earlier row is removed.
  const rowKeys = useRef<number[]>([])
  const nextKey = useRef(0)
  while (rowKeys.current.length < rules.length) rowKeys.current.push(nextKey.current++)
  rowKeys.current.length = rules.length

  return (
    <Stack gap="xs" className="rule-rows">
      {rules.length === 0 && (
        <EmptyState compact mood="asleep" title={t`No rules yet`} description={t`A series has to pass every rule.`} />
      )}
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
            <TermPicker
              kinds={['genre', 'tag']}
              tone={rule.mode === 'none' ? 'exclude' : 'include'}
              value={rule.terms}
              onChange={(terms) => update(i, { ...rule, terms })}
              group={i}
              onOpen={(name) => onOpen(i, name)}
            />
          </div>
          <ActionIcon
            className="rule-row-remove"
            variant="subtle"
            color="var(--danger)"
            size="lg"
            aria-label={t`Remove rule`}
            onClick={() => {
              rowKeys.current.splice(i, 1)
              onChange(rules.filter((_, j) => j !== i))
            }}
          >
            <IconTrash size={16} />
          </ActionIcon>
        </div>
      ))}
      <Group>
        <Button
          size="xs"
          variant="default"
          leftSection={<IconPlus size={16} />}
          onClick={() => onChange([...rules, { mode: rules.length === 0 ? 'all' : 'any', terms: [] }])}
        >
          <Trans>Add rule</Trans>
        </Button>
      </Group>
    </Stack>
  )
}

/**
 * A searchable list of picked genres and tags, one row each. Each tag is listed with its place in
 * the tag tree, because the names alone mislead ("Adult" is a sexual-content intensity, not an
 * age). A row sets the tag's strength in place; its chevron opens the rest on a page of its own.
 *
 * @param onOpen Opens a row's page in a host that has one (the filter panel). Without it the picker
 *   pages by itself.
 */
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
      {label && (
        <Text component="div" size="sm" fw={600}>
          {label}
        </Text>
      )}
      <TermSearch
        kinds={kinds}
        value={value}
        placeholder={placeholder}
        tone={tone}
        onPick={(term) => onChange([...value, term])}
        browse={[{ tone, value, onChange }]}
      />
      {value.length > 0 && (
        <TermRows
          group={group}
          tone={tone}
          terms={value}
          onChange={onChange}
          onOpen={onOpen ?? ((name) => page.show(group, name))}
        />
      )}
    </Stack>
  )
  if (onOpen) return main

  const opened = page.open
  const openTerm = opened ? value.find((term) => term.kind === 'tag' && sameName(term.name, opened.name)) : undefined
  if (opened && !openTerm) page.close()

  return (
    <TermPages
      pageKey={openTerm ? page.key : null}
      containerRef={page.containerRef}
      main={main}
      tagPage={
        openTerm && (
          <TagPage
            backRef={page.backRef}
            term={openTerm}
            tone={tone}
            allowHide={allowHide}
            onBack={page.close}
            onChange={(next) => onChange(value.map((term) => (term === openTerm ? next : term)))}
            onRemove={() => {
              onChange(value.filter((term) => term !== openTerm))
              page.close()
            }}
          />
        )
      }
    />
  )
}

const RESULT_LIMIT = 8

interface SearchResult {
  term: CatalogueTerm
  label: string
  path?: string
  count?: number
}

/**
 * The search over genres and tags. Its matches open under it in the panel's own flow, so nothing
 * floats over the rows. Enter takes the first match, Shift+Enter excludes it; the arrow keys walk
 * the list.
 */
interface BrowseTarget {
  tone: 'include' | 'exclude'
  value: CatalogueTerm[]
  onChange: (terms: CatalogueTerm[]) => void
}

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
  /** Every term already picked, which the matches leave out. */
  value: CatalogueTerm[]
  onPick: (term: CatalogueTerm, tone: 'include' | 'exclude') => void
  /** What picking a match does; `allowExclude` adds an exclude button beside an include. */
  tone?: 'include' | 'exclude'
  allowExclude?: boolean
  placeholder?: string
  /** The lists the tree browser can add to; with two, its button asks which. */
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

  const picked = useMemo(
    () => new Set(value.map((term) => `${term.kind}:${term.name.toLowerCase()}`)),
    [value],
  )
  const needle = search.trim().toLowerCase()
  // Not debounced: Enter right after typing has to take the match for what was typed.
  const results = useMemo(() => {
    if (!needle) return []
    const out: SearchResult[] = []
    if (kinds.includes('genre')) {
      for (const g of genreOptions) {
        if (!picked.has(`genre:${g.value.toLowerCase()}`) && g.label.toLowerCase().includes(needle)) {
          out.push({ term: { kind: 'genre', name: g.value }, label: g.label })
        }
      }
    }
    if (kinds.includes('tag')) {
      const skip = (option: TagOption) => picked.has(`tag:${option.name.toLowerCase()}`)
      for (const option of rankTagMatches(tagOptions ?? [], needle, RESULT_LIMIT, skip).items) {
        out.push({ term: { kind: 'tag', name: option.name }, label: option.name, path: option.path, count: option.count })
      }
    }
    return out.slice(0, RESULT_LIMIT)
  }, [needle, kinds, genreOptions, tagOptions, picked])
  const noTags = kinds.includes('tag') && !isLoading && !isError && (tagOptions?.length ?? 0) === 0

  const pick = (result: SearchResult, tone: 'include' | 'exclude') => {
    onPick(result.term, tone)
    setSearch('')
    inputRef.current?.focus()
  }

  const buttons = () => [...(listRef.current?.querySelectorAll<HTMLButtonElement>('[data-term-result]') ?? [])]
  const step = (from: number, by: number) => {
    const all = buttons()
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
        // While there is text, Escape clears it; a modal around the panel must not close on it.
        data-mantine-stop-propagation={search ? 'true' : undefined}
        leftSection={<IconSearch size={16} aria-hidden />}
        rightSectionPointerEvents="all"
        rightSection={
          !canBrowse ? undefined : browse.length > 1 ? (
            <Menu position="bottom-end" withinPortal>
              <Menu.Target>
                <ActionIcon variant="subtle" color="var(--neutral)" aria-label={t`Browse tags`}>
                  <IconListTree size={16} />
                </ActionIcon>
              </Menu.Target>
              <Menu.Dropdown>
                {browse.map((b) => (
                  <Menu.Item
                    key={b.tone}
                    leftSection={b.tone === 'include' ? <IconPlus size={16} /> : <IconMinus size={16} />}
                    onClick={() => setBrowsing(b.tone)}
                  >
                    {b.tone === 'include' ? t`Browse tags to include` : t`Browse tags to exclude`}
                  </Menu.Item>
                ))}
              </Menu.Dropdown>
            </Menu>
          ) : (
            <Tooltip label={t`Browse tags`} withArrow openDelay={300}>
              <ActionIcon
                variant="subtle"
                color="var(--neutral)"
                aria-label={t`Browse tags`}
                onClick={() => setBrowsing(browse[0].tone)}
              >
                <IconListTree size={16} />
              </ActionIcon>
            </Tooltip>
          )
        }
        onChange={(e) => setSearch(e.currentTarget.value)}
        onKeyDown={(e) => {
          if (e.nativeEvent.isComposing) return
          if (e.key === 'ArrowDown' && results.length > 0) {
            e.preventDefault()
            step(-1, 1)
          } else if (e.key === 'Enter' && results.length > 0) {
            e.preventDefault()
            pick(results[0], allowExclude && e.shiftKey ? 'exclude' : tone)
          } else if (e.key === 'Escape' && search) {
            e.preventDefault()
            setSearch('')
          }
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
                      if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
                        e.preventDefault()
                        step(i, e.key === 'ArrowDown' ? 1 : -1)
                      } else if (e.key === 'Enter' && e.shiftKey && allowExclude) {
                        e.preventDefault()
                        pick(result, 'exclude')
                      } else if (e.key === 'Escape') {
                        e.preventDefault()
                        inputRef.current?.focus()
                      }
                    }}
                  >
                    <span className="term-result-text">
                      <span className="term-result-name">{result.label}</span>
                      {result.path && <span className="term-result-path">{result.path}</span>}
                    </span>
                    {result.count != null && <span className="term-result-count">{formatNumber(result.count)}</span>}
                    {tone === 'exclude' ? (
                      <IconMinus size={16} className="term-result-exclude" aria-hidden />
                    ) : (
                      <IconPlus size={16} className="term-result-include" aria-hidden />
                    )}
                  </UnstyledButton>
                  {allowExclude && (
                    <ActionIcon
                      variant="subtle"
                      color="var(--danger)"
                      tabIndex={-1}
                      aria-label={t`Exclude ${match}`}
                      onClick={() => pick(result, 'exclude')}
                    >
                      <IconMinus size={16} />
                    </ActionIcon>
                  )}
                </li>
                )
              })}
            </ul>
          ) : (
            <div className="term-results-empty">
              {isLoading && kinds.includes('tag') ? (
                <span className="delayed-fallback" style={{ display: 'inline-flex' }}>
                  <Loader size="xs" />
                </span>
              ) : isError && kinds.includes('tag') && !kinds.includes('genre') ? (
                t`Couldn't load tags`
              ) : noTags && !kinds.includes('genre') ? (
                t`Tags appear once the recommendation index is built`
              ) : (
                t`No matches`
              )}
            </div>
          )}
        </div>
      )}
      {canBrowse && (
        <TagBrowserModal
          opened={browsing != null}
          onClose={() => setBrowsing(null)}
          kinds={kinds}
          tone={browseTarget.tone}
          value={browseTarget.value}
          onChange={browseTarget.onChange}
        />
      )}
    </div>
  )
}

/**
 * Tag name (lower-cased) to its option, and how many tags sit under it in the tree, for rows that
 * need the path, the subtag count and whether subtags exist at all.
 */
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

function TermRows({
  group,
  tone,
  terms,
  markGenres = false,
  onChange,
  onOpen,
}: {
  group: TermGroup
  tone: 'include' | 'exclude'
  terms: CatalogueTerm[]
  /** Marks a tag that is also a genre chip, which the simple view treats as one filter. */
  markGenres?: boolean
  onChange: (terms: CatalogueTerm[]) => void
  onOpen: (name: string) => void
}) {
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

function TermRow({
  term,
  tone,
  info,
  genre,
  openKey,
  onChange,
  onRemove,
  onOpen,
}: {
  term: CatalogueTerm
  tone: 'include' | 'exclude'
  info?: { option: TagOption; subtags: number }
  genre: boolean
  openKey: string
  onChange: (term: CatalogueTerm) => void
  onRemove: () => void
  onOpen: () => void
}) {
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
        {term.subtags && (info?.subtags ?? 0) > 0 && (
          <span className="term-row-sub">+{formatNumber(info!.subtags)}</span>
        )}
      </div>
      {isTag && (
        <>
          <SegmentedControl
            className="term-row-level"
            size="xs"
            aria-label={t`How strongly ${name} must apply`}
            value={level}
            onChange={(v) => onChange(withLevel(term, v as TermLevel))}
            data={LEVELS.map((value) => ({
              value,
              label: (
                <span className="term-level-name">
                  <TierDot level={value} />
                  {labels[value]}
                </span>
              ),
            }))}
          />
          <span className="term-row-value">
            <TierDot level={level} />
            {labels[level]}
          </span>
          {canSubtag ? (
            <Tooltip label={t`Include subtags`} withArrow openDelay={300}>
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
          ) : (
            <span className="term-row-subtags term-row-spacer" aria-hidden />
          )}
          <ActionIcon
            variant="subtle"
            color="var(--neutral)"
            data-term-open={openKey}
            aria-label={t`More options for ${name}`}
            onClick={onOpen}
          >
            <IconChevronRight size={16} />
          </ActionIcon>
        </>
      )}
      <ActionIcon
        className="term-row-remove"
        variant="subtle"
        color="var(--neutral)"
        aria-label={t`Remove ${name}`}
        onClick={onRemove}
      >
        <IconX size={16} />
      </ActionIcon>
    </div>
  )
}

/**
 * One picked tag's page: its strength with a count for each choice, subtags, moving it to the
 * other list, removing it, and hiding it everywhere. It sits in the panel, not over it.
 */
function TagPage({
  backRef,
  term,
  tone,
  allowHide,
  onBack,
  onChange,
  onRemove,
  onFlip,
}: {
  backRef: RefObject<HTMLButtonElement | null>
  term: CatalogueTerm
  tone: 'include' | 'exclude'
  allowHide: boolean
  onBack: () => void
  onChange: (term: CatalogueTerm) => void
  onRemove: () => void
  onFlip?: () => void
}) {
  const { t } = useLingui()
  const info = useTagInfo().get(term.name)
  const { data } = useTagLevels(term.name, !!term.subtags)
  const counts = data?.counts
  const hideEverywhere = useHideEverywhere()
  const name = term.name
  const subtags = info?.subtags ?? 0
  const gloss = useGlossaryOptions()
  const glossary = glossName(name, gloss).entries

  const choice = (value: TermLevel, label: string, count: number | undefined, hint?: string): DrillChoice => ({
    value,
    hint,
    label: (
      <span className="term-level-choice">
        <span className="term-level-name">
          <TierDot level={value} />
          {label}
        </span>
        {count != null && <span className="term-level-count">{formatNumber(count)}</span>}
      </span>
    ),
  })

  return (
    <div
      className="term-page"
      // A modal around the panel closes on Escape from a window listener; this marks focused
      // controls so the press goes back a page instead.
      onFocus={(e) => e.target.setAttribute('data-mantine-stop-propagation', 'true')}
      onKeyDown={(e) => {
        if (e.key === 'Escape' && !e.defaultPrevented) {
          e.preventDefault()
          onBack()
        }
      }}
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
      {glossary.length > 0 && (
        <div className="term-page-gloss">
          <GlossaryCard entries={glossary} />
        </div>
      )}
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
          {tone === 'include' ? (
            <IconMinus size={16} className="drill-row-icon" aria-hidden />
          ) : (
            <IconPlus size={16} className="drill-row-icon" aria-hidden />
          )}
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
          <UnstyledButton
            className="drill-row term-page-danger"
            disabled={!hideEverywhere.ready || hideEverywhere.isPending}
            onClick={() => hideEverywhere.hide({ kind: 'tag', name }, onRemove)}
          >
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
  return useCallback(
    (name: string) => options.find((o) => o.value.toLowerCase() === name.toLowerCase())?.label ?? name,
    [options],
  )
}

/** Appends one term to the never-show list. */
export function useHideEverywhere() {
  const { data } = useHiddenContent()
  const save = useSaveHiddenContent()
  return {
    isPending: save.isPending,
    ready: data !== undefined,
    /** `onSaved` runs once the term is on the list, so a failed save leaves the caller's state alone. */
    hide: (term: CatalogueTerm, onSaved?: () => void) => {
      if (!data) return
      const current = data.terms ?? []
      if (current.some((c) => c.kind === term.kind && c.name.toLowerCase() === term.name.toLowerCase())) {
        onSaved?.()
        return
      }
      save.mutate({ terms: [...current, term] }, { onSuccess: () => onSaved?.() })
    },
  }
}

/**
 * Short labels for active rules, for the collapsed-panel summaries and the Recommended tab's chips.
 * Genres render translated; tags stay as MangaBaka names, which is all there is for them.
 */
export function useRuleChips() {
  const { t } = useLingui()
  const renderGenre = useGenreLabel()
  return useCallback(
    (rules: CatalogueRule[]) =>
      rules.map((rule) => {
        const names = rule.terms
          .map((term) => (term.kind === 'genre' ? renderGenre(term.name) : term.name))
          .join(rule.mode === 'any' ? ' / ' : ', ')
        return rule.mode === 'none' ? t`not ${names}` : names
      }),
    [renderGenre, t],
  )
}

/**
 * The live "N series match" line. Debounced on the filters' JSON, since the panel's `build()` is a
 * fresh object every render and a slider drag would otherwise be a request per pixel.
 */
export function FilterMatchCount({
  filters,
  feed = 'Popular',
  genre,
}: {
  filters: RecommendationFilters
  feed?: string
  genre?: string | null
}) {
  const key = JSON.stringify(filters)
  const [debounced] = useDebouncedValue(key, 400)
  const request = useMemo(
    () => ({ feed, genre: genre ?? null, filters: JSON.parse(debounced) as RecommendationFilters }),
    [feed, genre, debounced],
  )
  const { data, isFetching } = useDiscoverCount(request)
  const count = data?.count

  if (count == null) {
    return isFetching ? (
      <span className="delayed-fallback" style={{ display: 'inline-flex' }}>
        <Loader size="xs" />
      </span>
    ) : null
  }
  return (
    <Text size="sm" c="var(--ink-3)" style={{ opacity: isFetching ? 0.6 : 1 }}>
      <Plural value={count} one="# series matches" other="# series match" />
    </Text>
  )
}
