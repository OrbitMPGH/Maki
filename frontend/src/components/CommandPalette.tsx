import { Box, type MantineTransition, ScrollArea, Stack, Text } from '@mantine/core'
import { useDisclosure, useMediaQuery } from '@mantine/hooks'
import { IconArchive, IconBell, IconBooks, IconPlus, IconSend, IconSettings } from '../lib/icons'
import { memo, useCallback, useDeferredValue, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { exactTitlesFirst, fuzzyFilter, titleIndex } from '../lib/fuzzySearch'
import { DUR, EASE_ARRIVE_CSS, MOVE, pacedMs } from '../lib/motion'
import { reduceMotion } from '../lib/a11yPrefs'
import { Link, useNavigate } from 'react-router-dom'
import { useSeries } from '../api/hooks'
import { useAuth } from '../auth/AuthProvider'
import { findSettings } from '../lib/settingsFind'
import { SETTINGS_SECTIONS, SETTINGS_TABS, matchesSettingsQuery, settingsPath, type SettingsEntry } from '../pages/settings/registry'
import { useVisibleSettingsEntries } from '../pages/settings/useVisibleSettingsEntries'
import { useLingui } from '@lingui/react'
import { Trans, useLingui as useLinguiMacro } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import { useLabel } from '../i18n-context'
import { seriesStatusVisual } from './ui/status'
import { Modal } from './ui/Modal'
import { SeriesLine } from './ui/SeriesLine'
import { EmptyState } from './ui/EmptyState'
import { Note } from './ui/Note'
import { SearchInput } from './ui/SearchInput'
import { ListError, SkeletonRows, listState } from './ui/ListState'
import type { NavItem } from '../nav'
import { MODAL_SIZE } from './ui/modalSizes'
import { useShortcut } from '../lib/shortcuts'
import { preloadRoute } from '../lib/routePreload'
import { CommandPaletteTrigger } from './CommandPaletteTrigger'

const LIST_MAX_HEIGHT = 360
/** Mantine's `pop` with opacity listed first, the order EASE_ARRIVE_CSS is written for. */
const PALETTE_POP: MantineTransition = {
  in: { opacity: 1, transform: 'scale(1)' },
  out: { opacity: 0, transform: `scale(${MOVE.open})` },
  common: { transformOrigin: 'center center' },
  transitionProperty: 'opacity, transform',
}

interface Props {
  navItems: NavItem[]
}

interface ModalProps extends Props {
  opened: boolean
  onClose: () => void
  /** What it opens with in its field. */
  startWith?: string
}

type Result =
  | { kind: 'nav'; key: string; label: string; sub: string; icon: NavItem['icon']; path: string }
  | { kind: 'setting'; key: string; label: string; sub: string; icon: NavItem['icon']; path: string }
  | {
      kind: 'series'
      key: string
      id: number
      label: string
      sub: string
      coverUrl: string | null
      path: string
      /** The other title the query matched, when the shown one has no match to mark. */
      alt: string | null
    }
  | { kind: 'search'; key: string; label: string; sub: string; path: string }

const MAX_SERIES_RESULTS = 8

/**
 * Wraps the parts of `label` that match a term in <mark>. The plain parts stay bare text nodes
 * rather than spans (Mantine's Highlight wraps them), because the accessible name drops the space at
 * the edge of a span and the row would be announced as "PaperMoon Detective".
 */
function markMatches(label: string, terms: string[]): ReactNode {
  if (terms.length === 0) return label
  const escaped = [...terms]
    .sort((a, b) => b.length - a.length)
    .map((term) => term.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'))
  const parts = label.split(new RegExp(`(${escaped.join('|')})`, 'gi'))
  return parts.map((part, i) => (i % 2 === 1 ? <mark key={i}>{part}</mark> : part))
}

const pathOf = (path: string) => new URL(path, window.location.origin).pathname

function containsTerm(text: string, terms: string[]) {
  const lower = text.toLowerCase()
  return terms.some((term) => lower.includes(term.toLowerCase()))
}

/** The first other title holding the whole query, else any of its words; null when the shown one already has a match. */
function matchingAltTitle(label: string, others: (string | null | undefined)[], terms: string[]): string | null {
  if (terms.length === 0 || containsTerm(label, terms)) return null
  const candidates = others.filter((o): o is string => !!o && o !== label)
  return (
    candidates.find((o) => containsTerm(o, terms.slice(0, 1))) ??
    candidates.find((o) => containsTerm(o, terms)) ??
    null
  )
}

export default function CommandPalette({ navItems }: Props) {
  const [opened, { open, close }] = useDisclosure(false)
  useShortcut('app.search', open, { inFields: true })
  return (
    <>
      <CommandPaletteTrigger onOpen={open} />
      <CommandPaletteModal navItems={navItems} opened={opened} onClose={close} />
    </>
  )
}

const optionId = (listId: string, i: number) => `${listId}-option-${i}`

/** Memoised, so that a typed letter does not wait for the rows of the previous one to render again. */
const PaletteRows = memo(function PaletteRows({ results, selected, highlightTerms, canAdd, listId, onHover, onPick }: {
  results: Result[]
  selected: number
  highlightTerms: string[]
  canAdd: boolean
  listId: string
  onHover: (index: number) => void
  onPick: (result: Result) => void
}) {
  return results.map((r, i) => (
    <Box
      key={r.key}
      component={Link}
      to={r.path}
      tabIndex={-1}
      id={optionId(listId, i)}
      role="option"
      aria-selected={i === selected}
      px="sm"
      py={8}
      className="command-palette-item"
      data-active={i === selected}
      onMouseEnter={() => onHover(i)}
      // Focus stays in the search field, also when a row opens in another tab.
      onMouseDown={(e) => e.preventDefault()}
      onClick={(e) => {
        if (e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return
        e.preventDefault()
        onPick(r)
      }}
    >
      {r.kind === 'series' ? null : r.kind !== 'search' ? (
        <r.icon size={18} />
      ) : canAdd ? (
        <IconPlus size={18} />
      ) : (
        <IconSend size={18} />
      )}
      {r.kind === 'series' ? (
        <SeriesLine
          size="sm"
          link={false}
          seriesId={r.id}
          title={markMatches(r.label, highlightTerms)}
          coverUrl={r.coverUrl}
          visual={r.coverUrl ? undefined : <IconBooks size={18} />}
          meta={[r.alt && <span key="alt">{markMatches(r.alt, highlightTerms)}</span>]}
          keep={r.sub}
        />
      ) : (
        <Stack gap={0} style={{ minWidth: 0 }}>
          <Text size="sm" fw={600} truncate>
            {/* A label that is the query itself would be marked as a whole. */}
            {r.kind === 'search' || r.key === 'find-in-settings' ? r.label : markMatches(r.label, highlightTerms)}
          </Text>
          <Text size="xs" c="var(--ink-3)" truncate>
            {r.sub}
          </Text>
        </Stack>
      )}
    </Box>
  ))
})

export function CommandPaletteModal({ navItems, opened, onClose: close, startWith = '' }: ModalProps) {
  const [query, setQuery] = useState('')
  // The letter shows first, the results for it right after.
  const searched = useDeferredValue(query)
  const [selected, setSelected] = useState(0)
  const navigate = useNavigate()
  // The full library list is only needed once the palette is open; the cache still serves it
  // from other pages while closed.
  const seriesQuery = useSeries(opened)
  const { data: series } = seriesQuery
  const seriesPhase = listState(seriesQuery)
  const { can } = useAuth()
  const { _, i18n } = useLingui()
  const { t } = useLinguiMacro()
  const renderLabel = useLabel()
  const canAdd = can('AddSeries')
  const phone = useMediaQuery('(max-width: 47.9375em)', false, { getInitialValueInEffect: false })
  const listRef = useRef<HTMLDivElement>(null)
  const inputRef = useRef<HTMLInputElement>(null)
  const keyboardMoved = useRef(false)
  const listId = useId()
  const visibleSettings = useVisibleSettingsEntries()

  // Keys pressed before the results for the typed text were there.
  const earlyKeys = useRef<string[]>([])

  // The text stays while the window fades out and goes once it is gone. Opened again before that, it
  // starts anew too.
  const clear = (text = '') => {
    setQuery(text)
    setSelected(0)
  }
  const [wasOpened, setWasOpened] = useState(opened)
  if (wasOpened !== opened) {
    setWasOpened(opened)
    if (opened) clear(startWith)
  }
  useEffect(() => {
    if (!opened) earlyKeys.current = []
  }, [opened])

  // Typing the displayed name has to find the series even when a language preference has moved it
  // off the canonical title, and typing the canonical name still has to.
  const seriesTitles = useMemo(
    () =>
      titleIndex(series ?? [], (s) => [
        s.title, s.displayTitle, s.sortTitle, s.originalTitle, ...(s.altTitleNames ?? []),
      ]),
    [series],
  )

  // The whole query first, then its words, since a fuzzy or multi-word match rarely contains the
  // query as typed. A typo match highlights nothing, which is honest about what matched.
  const highlightTerms = useMemo(() => {
    const typed = searched.trim()
    if (!typed) return []
    return [typed, ...typed.split(/\s+/).filter((w) => w.length > 1)]
  }, [searched])

  const results = useMemo<Result[]>(() => {
    const q = searched.trim().toLowerCase()

    // Where the setting stands: its tab, and the section of it (or of its card) where the tab has some.
    const settingsPlace = (entry: SettingsEntry) => {
      const tab = SETTINGS_TABS.find((candidate) => candidate.key === entry.tab)!
      const card = entry.within ? visibleSettings.find((e) => e.id === entry.within) : entry
      const section = SETTINGS_SECTIONS.find((candidate) => candidate.id === card?.section)
      return {
        icon: section?.icon ?? tab.icon,
        sub: [_(msg`Settings`), _(tab.label), section && _(section.title)].filter(Boolean).join(', '),
      }
    }
    // Rendered here rather than taken from the table, and the memo depends on the active locale
    // below, because the nav labels are descriptors. Matching against them unrendered would search
    // English while the user reads their own language, which looks like search quietly breaking.
    const navMatches = navItems
      .map((item) => ({ item, label: _(item.label) }))
      .filter(({ label }) => !q || label.toLowerCase().includes(q))
      .map(({ item, label }) => ({
        kind: 'nav' as const,
        key: `nav-${item.path}`,
        label,
        sub: _(msg`Page`),
        icon: item.icon,
        path: item.path,
      }))

    // Not a sidebar page, so it only turns up when searched for, and only for whoever has the library.
    const archivedLabel = _(msg({ message: 'Archived', context: 'series' }))
    const archivedNav =
      q && navItems.some((item) => item.path === '/library') && archivedLabel.toLowerCase().includes(q)
        ? [
            {
              kind: 'nav' as const,
              key: 'nav-/library/archived',
              label: archivedLabel,
              sub: _(msg`Page`),
              icon: IconArchive,
              path: '/library/archived',
            },
          ]
        : []

    // Reached from the bell rather than the sidebar, and open to every signed-in user.
    const notificationsLabel = _(msg`Notifications`)
    const notificationsNav =
      !q || notificationsLabel.toLowerCase().includes(q)
        ? [
            {
              kind: 'nav' as const,
              key: 'nav-/notifications',
              label: notificationsLabel,
              sub: _(msg`Page`),
              icon: IconBell,
              path: '/notifications',
            },
          ]
        : []

    // Individual settings, not just the Settings page: a card is only reachable now if you know
    // which tab it sits under, and searching is the answer to that. Filtered by what the caller may
    // actually see, so a non-admin is never sent to a tab that doesn't exist for them.
    const settingMatches = q
      ? visibleSettings
          .filter((e) => matchesSettingsQuery(e, q, _))
          .map((e) => ({
            kind: 'setting' as const,
            key: `setting-${e.id}`,
            label: _(e.title),
            ...settingsPlace(e),
            path: settingsPath(e),
          }))
      : []
    // Settings finds more than this list: several words in any order, and without their accents.
    const findInSettings =
      q && settingMatches.length === 0 && findSettings(visibleSettings, q, _).length > 0
        ? [
            {
              kind: 'nav' as const,
              key: 'find-in-settings',
              label: _(msg`Find “${searched.trim()}” in Settings`),
              sub: _(msg`Settings`),
              icon: IconSettings,
              path: `/settings?find=${encodeURIComponent(searched.trim())}`,
            },
          ]
        : []

    const seriesMatches = q
      ? exactTitlesFirst(fuzzyFilter(series ?? [], q, seriesTitles), q, seriesTitles)
          .slice(0, MAX_SERIES_RESULTS)
          .map((s) => ({
            kind: 'series' as const,
            key: `series-${s.id}`,
            id: s.id,
            label: s.displayTitle,
            sub: s.archivedAt != null ? archivedLabel : renderLabel(seriesStatusVisual(s.status).label),
            coverUrl: s.coverUrl,
            path: `/series/${s.id}`,
            alt: matchingAltTitle(
              s.displayTitle,
              [
                s.title, s.originalTitle,
                ...(s.altTitleNames ?? s.altTitles?.map((a) => a.title) ?? []),
              ],
              highlightTerms,
            ),
          }))
      : []

    // Last, always: the palette only searches the local library, so a title that isn't in it yet
    // has no result at all. This hands the same typed text to /add, which searches MangaBaka:
    // "add" or "request" depending on what the caller may do, matching the page's own verb.
    const typed = searched.trim()
    const searchFallback: Result[] = q
      ? [
          {
            kind: 'search' as const,
            key: 'search-metadata',
            label: _(msg`Search for “${typed}”`),
            sub: canAdd ? _(msg`Add series`) : _(msg`Request series`),
            path: `/add?q=${encodeURIComponent(typed)}`,
          },
        ]
      : []

    return [...navMatches, ...notificationsNav, ...archivedNav, ...settingMatches, ...findInSettings, ...seriesMatches, ...searchFallback]
  }, [searched, navItems, series, seriesTitles, visibleSettings, canAdd, renderLabel, highlightTerms, _, i18n.locale])

  const resultIdentity = useMemo(() => results.map((r) => r.key).join('\0'), [results])
  const [prevResultIdentity, setPrevResultIdentity] = useState(resultIdentity)
  if (prevResultIdentity !== resultIdentity) {
    setPrevResultIdentity(resultIdentity)
    setSelected(0)
  }

  // The list stops at the last row that fits whole under the cap, so the panel never ends on half
  // a row. Rows differ in height (an alternate title adds a line), so it is measured, not fixed.
  const rowsRef = useRef<HTMLDivElement | null>(null)
  const rowsWrapRef = useRef<HTMLDivElement | null>(null)
  const highlightRef = useRef<HTMLDivElement | null>(null)
  const highlightIdentityRef = useRef<string | null>(null)
  const highlightEnableFrameRef = useRef(0)
  const [listMax, setListMax] = useState<number>()
  const fitList = useCallback(() => {
    const stack = rowsRef.current
    if (!stack) return
    const cap = Math.min(LIST_MAX_HEIGHT, window.innerHeight * 0.6)
    const pad = parseFloat(getComputedStyle(stack).paddingBottom) || 0
    let fit = cap
    for (const row of Array.from(stack.children) as HTMLElement[]) {
      const top = row.offsetParent === stack ? row.offsetTop : row.offsetTop - stack.offsetTop
      const bottom = top + row.offsetHeight + pad
      if (bottom > cap) break
      fit = bottom
    }
    setListMax(Math.round(fit))
  }, [])
  const syncHighlight = useCallback(
    (animate: boolean) => {
      const wrap = rowsWrapRef.current
      const stack = rowsRef.current
      const bar = highlightRef.current
      if (!wrap || !stack || !bar) return
      if (highlightEnableFrameRef.current) {
        cancelAnimationFrame(highlightEnableFrameRef.current)
        highlightEnableFrameRef.current = 0
      }
      const active = stack.querySelector<HTMLElement>('[data-active="true"]')
      if (!active || results.length === 0) {
        delete wrap.dataset.highlightReady
        delete bar.dataset.animated
        bar.style.opacity = '0'
        return
      }
      const height = active.offsetHeight
      if (height === 0) return
      let top = active.offsetTop
      let parent = active.offsetParent as HTMLElement | null
      while (parent && parent !== wrap && wrap.contains(parent)) {
        top += parent.offsetTop
        parent = parent.offsetParent as HTMLElement | null
      }
      if (animate) {
        bar.dataset.animated = ''
      } else {
        delete bar.dataset.animated
      }
      bar.style.transform = `translate3d(0, ${top}px, 0)`
      bar.style.height = `${height}px`
      bar.style.opacity = '1'
      wrap.dataset.highlightReady = ''
      if (!animate) {
        highlightEnableFrameRef.current = requestAnimationFrame(() => {
          highlightEnableFrameRef.current = 0
          if (bar.isConnected) bar.dataset.animated = ''
        })
      }
    },
    [results.length],
  )
  const rowsRefCallback = useCallback(
    (el: HTMLDivElement | null) => {
      rowsRef.current = el
      fitList()
      if (el) syncHighlight(false)
    },
    [fitList, syncHighlight],
  )
  useLayoutEffect(fitList, [fitList, results])
  useLayoutEffect(() => {
    if (!opened) {
      highlightIdentityRef.current = null
      return
    }
    const sameList = highlightIdentityRef.current === resultIdentity
    highlightIdentityRef.current = resultIdentity
    if (!sameList && listRef.current) {
      listRef.current.scrollTop = 0
    }
    syncHighlight(sameList)
  }, [opened, selected, resultIdentity, syncHighlight])
  useEffect(() => {
    if (!opened) return
    const resync = () => {
      fitList()
      syncHighlight(false)
    }
    window.addEventListener('resize', resync)
    const stack = rowsRef.current
    const observer = typeof ResizeObserver !== 'undefined' && stack ? new ResizeObserver(resync) : null
    if (observer && stack) observer.observe(stack)
    return () => {
      window.removeEventListener('resize', resync)
      observer?.disconnect()
    }
  }, [opened, fitList, syncHighlight])
  useEffect(
    () => () => {
      if (highlightEnableFrameRef.current) cancelAnimationFrame(highlightEnableFrameRef.current)
    },
    [],
  )

  // Only a keyboard move scrolls: a mouse hover is already on a visible row, and scrolling under
  // the pointer would make the list chase it.
  useEffect(() => {
    if (!keyboardMoved.current) return
    keyboardMoved.current = false
    listRef.current
      ?.querySelector('[data-active="true"]')
      ?.scrollIntoView({ block: 'nearest' })
  }, [selected])

  // The highlighted row's page chunk loads ahead, so picking it lands with its page transition.
  const highlightedPath = opened ? results[selected]?.path : undefined
  useEffect(() => {
    if (highlightedPath) preloadRoute(pathOf(highlightedPath))
  }, [highlightedPath])

  const go = useCallback(
    (result: Result) => {
      preloadRoute(pathOf(result.path))
      navigate(result.path)
      close()
    },
    [navigate, close],
  )

  const press = (keys: string[]) => {
    let at = selected
    for (const key of keys) {
      if (key === 'Enter') {
        if (results[at]) go(results[at])
        return
      }
      if (results.length) at = (at + (key === 'ArrowDown' ? 1 : -1) + results.length) % results.length
    }
    keyboardMoved.current = true
    setSelected(at)
  }
  // Early keys act on the results they were meant for, not on the previous ones. A layout effect, or a key
  // pressed right after those results came would go first.
  useLayoutEffect(() => {
    if (searched === query && earlyKeys.current.length > 0) press(earlyKeys.current.splice(0))
  })

  function onKeyDown(e: React.KeyboardEvent) {
    // The rows of a closing window are still there to be picked a second time.
    if (!opened) return
    // An IME uses Enter and the arrows to pick and commit a candidate (Safari reports keyCode 229).
    if (e.nativeEvent.isComposing || e.keyCode === 229) return
    if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp' && e.key !== 'Enter') return
    e.preventDefault()
    if (searched === query) press([e.key])
    else earlyKeys.current.push(e.key)
  }

  // Kept between renders, so that the render for a typed letter leaves the list alone.
  const showEmpty = results.length === 0 && (seriesPhase === 'ready' || seriesPhase === 'empty')
  const list = useMemo(
    () => (
      <ScrollArea.Autosize
        mah={phone ? undefined : listMax ?? `min(${LIST_MAX_HEIGHT}px, 60dvh)`}
        type="auto"
        scrollbars="y"
        viewportRef={listRef}
        className="command-palette-list"
      >
        <div ref={rowsWrapRef} className="command-palette-rows-wrap">
          <div ref={highlightRef} className="command-palette-highlight" aria-hidden />
          <Stack ref={rowsRefCallback} gap={2} p="xs" id={listId} role={results.length > 0 ? 'listbox' : undefined}>
            {showEmpty && (
              <EmptyState compact mood="asking" title={t`No matches`} />
            )}
            <PaletteRows
              results={results}
              selected={selected}
              highlightTerms={highlightTerms}
              canAdd={canAdd}
              listId={listId}
              onHover={setSelected}
              onPick={go}
            />
          </Stack>
        </div>
      </ScrollArea.Autosize>
    ),
    [results, selected, highlightTerms, canAdd, listId, go, listMax, phone, rowsRefCallback, showEmpty, t],
  )

  return (
    <>
      {/* Explicit zIndex: opened globally via the mod+K hotkey, which stays live even while
          another modal is open, so this must render above the highest zIndex any other modal
          in the app uses (DiscoverDetailModal's 1000/1001). */}
      <Modal
        opened={opened}
        onClose={close}
        onExitTransitionEnd={() => clear()}
        centered={false}
        yOffset="min(14dvh, 112px)"
        phone="full"
        className="command-palette-window"
        // On a phone nothing outside it is left to press.
        withCloseButton={phone}
        closeButtonProps={{ 'aria-label': t`Close` }}
        padding={0}
        size={MODAL_SIZE.default}
        transitionProps={{
          transition: reduceMotion() ? 'fade' : PALETTE_POP,
          duration: reduceMotion() ? 0 : pacedMs(DUR.fast),
          timingFunction: EASE_ARRIVE_CSS,
        }}
        zIndex={1100}
        attributes={{ content: { 'aria-label': t`Search` } }}
      >
        <Stack gap={0}>
          <SearchInput
            ref={inputRef}
            aria-label={t`Jump to a series, page or setting…`}
            autoFocus
            data-autofocus
            value={query}
            onChange={(e) => {
              earlyKeys.current = []
              setQuery(e.currentTarget.value)
            }}
            onClear={() => {
              earlyKeys.current = []
              setQuery('')
              inputRef.current?.focus()
            }}
            onKeyDown={onKeyDown}
            placeholder={phone ? t`Search or jump to…` : t`Jump to a series, page or setting…`}
            role="combobox"
            aria-expanded
            aria-controls={listId}
            aria-autocomplete="list"
            aria-activedescendant={results.length > 0 ? optionId(listId, selected) : undefined}
            variant="unstyled"
            size="lg"
            className="command-palette-field"
            ps="md"
            pe={phone ? 56 : 'md'}
            py={4}
            style={{ borderBottom: '1px solid var(--border)' }}
          />
          {list}
          {/* Series are the one part of the list that waits on the server; pages and settings are local. */}
          {query.trim() && seriesPhase === 'pending' && (
            <Box px="md" pb="xs" aria-busy className="delayed-fallback">
              <SkeletonRows rows={2} height={44} gap={2} />
            </Box>
          )}
          {query.trim() && seriesPhase === 'offline' && (
            <Box px="md" pb="xs">
              <Note>
                <Trans>Your library can't be searched offline.</Trans>
              </Note>
            </Box>
          )}
          {query.trim() && seriesPhase === 'error' && (
            <Box px="xs" pb="xs">
              <ListError title={t`Couldn't search your library`} error={seriesQuery.error} onRetry={seriesQuery.refetch} />
            </Box>
          )}
        </Stack>
      </Modal>
    </>
  )
}
