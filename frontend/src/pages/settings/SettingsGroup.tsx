import '../../styles/settings-group.css'
import { useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { Skeleton } from '@mantine/core'
import { Trans } from '@lingui/react/macro'
import { UnsavedOf } from '../../components/settings/SaveButton'
import { SettingsHelp } from '../../components/settings/SettingsHelp'
import {
  ROWS,
  SettingsAwayContext,
  SettingsGroupContext,
  SettingsPlaceContext,
  SettingsShownContext,
  paneProps,
  paneState,
  usePaneMotion,
  type PaneControls,
  type SettingsGroupApi,
  type SettingsPlaceKind,
} from '../../components/settings/settingsPlace'
import { useSettingsSectionShown } from '../../components/settings/settingsTarget'
import { listState, type ListQuery } from '../../components/ui/ListState'
import { Panel } from '../../components/ui/Panel'
import { useLabel } from '../../i18n-context'
import { reduceMotion } from '../../lib/a11yPrefs'
import { IconDeviceMobile } from '../../lib/icons'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { pageTopEdge } from '../../lib/pageEdges'
import { useModalHistory } from '../../lib/useModalHistory'
import { SETTINGS_ENTRIES, SETTINGS_SECTIONS, type SettingsSectionDef } from './registry'

/**
 * One section of a settings tab: a heading and one panel in which every `SettingsPlace` stands as rows, as a
 * row that opens a page, or as a row that opens in place. Draws nothing when the account may see none of the
 * section's entries.
 *
 * Every card stays mounted for as long as the tab is open, whichever page is on screen, so what someone typed
 * is never lost to a look at another page. The panel therefore holds two panes: the cards with their rows,
 * and beside them the pages, each drawn there by its card through a portal and only hidden once it was opened.
 */
export function SettingsGroup({
  section,
  note,
  actions,
  children,
}: {
  /** From SETTINGS_SECTIONS. */
  section: string
  /** One sentence, only when it adds a consequence. */
  note?: ReactNode
  /** The heading's buttons, when they belong to no card. */
  actions?: ReactNode
  children: ReactNode
}) {
  const shown = useContext(SettingsShownContext)
  const def = SETTINGS_SECTIONS.find((s) => s.id === section)
  if (!def) throw new Error(`No settings section "${section}" in the registry`)
  if (!SETTINGS_ENTRIES.some((e) => e.section === section && (!shown || shown.has(e.id)))) return null
  return (
    <Group def={def} note={note} actions={actions}>
      {children}
    </Group>
  )
}

/** Groups with an open page, the last one opened at the end: Escape closes that one, as Back does. */
const openGroups: object[] = []

const TEXT_FIELDS =
  'input:not([type="checkbox"], [type="radio"], [type="range"]), textarea, select, [contenteditable="true"]'
const OVERLAYS = '[role="dialog"], [role="alertdialog"], [role="menu"], [role="listbox"], .mantine-Popover-dropdown'

/** Escape, or another key of the page's own, belongs to the field that has the focus or to whatever is open over the page. */
export function escapeIsTaken(target: EventTarget | null) {
  if (target instanceof Element && target.closest(`${TEXT_FIELDS}, ${OVERLAYS}`)) return true
  return [...document.querySelectorAll(OVERLAYS)].some((el) => el.getClientRects().length > 0)
}

function Group({ def, note, actions, children }: { def: SettingsSectionDef; note?: ReactNode; actions?: ReactNode; children: ReactNode }) {
  const renderLabel = useLabel()
  const Icon = def.icon
  const titleId = `section-${def.id}-title`
  const root = useRef<HTMLElement>(null)
  const box = useRef<HTMLDivElement>(null)
  const rows = useRef<HTMLDivElement>(null)
  const [pages, setPages] = useState<HTMLElement | null>(null)
  const [heading, setHeading] = useState<HTMLElement | null>(null)

  const [panes, setPanes] = useState<{ current: string; leaving: string | null; forward: boolean }>({
    current: ROWS,
    leaving: null,
    forward: true,
  })
  const [steps, setSteps] = useState<Record<string, number>>({})
  /** The same as `panes.current`, but right between two renders as well. */
  const current = useRef(ROWS)
  const controls = useRef(new Map<string, PaneControls>())

  const move = useCallback((to: string) => {
    const from = current.current
    if (from === to) return
    current.current = to
    setPanes({ current: to, leaving: from, forward: to !== ROWS })
    if (to !== ROWS) controls.current.get(from)?.leave?.()
  }, [])
  const hide = useCallback(
    (key: string) => {
      if (current.current === key) move(ROWS)
    },
    [move],
  )
  const close = useCallback(() => {
    const open = controls.current.get(current.current)
    if (open?.leave) open.leave()
    else move(ROWS)
  }, [move])
  const closeFor = useCallback(
    (entry: string) => {
      const open = controls.current.get(current.current)
      if (open && open.entry !== entry) close()
    },
    [close],
  )
  const register = useCallback((key: string, next: PaneControls) => {
    controls.current.set(key, next)
    setSteps((all) => ((all[key] ?? 0) === next.steps ? all : { ...all, [key]: next.steps }))
  }, [])
  const forget = useCallback(
    (key: string) => {
      controls.current.delete(key)
      hide(key)
    },
    [hide],
  )
  const exited = useCallback(
    (key: string) => setPanes((all) => (all.leaving === key ? { ...all, leaving: null } : all)),
    [],
  )
  /** One page back, which from a page without pages of its own is the rows. */
  const back = useCallback(() => {
    const open = controls.current.get(current.current)
    if (open?.back) open.back()
    else move(ROWS)
  }, [move])

  const paged = panes.current !== ROWS
  useModalHistory(
    paged,
    () => {
      // Several entries at once (a long press on Back): out, whatever page it is on.
      if ((controls.current.get(current.current)?.steps ?? 0) > 0) close()
      else back()
    },
    {
      canStepBack: (steps[panes.current] ?? 0) > 0,
      stepBack: () => {
        const left = controls.current.get(current.current)?.steps ?? 0
        back()
        return left > 1
      },
    },
  )
  useSettingsSectionShown(def.id, close)

  // Asked before anything handles the key and answered after everything has: by then a menu that Escape
  // closed is gone, and it was the one meant.
  useEffect(() => {
    if (!paged) return
    const me = {}
    openGroups.push(me)
    let mine = false
    const before = (event: KeyboardEvent) => {
      mine = event.key === 'Escape' && !event.isComposing && openGroups.at(-1) === me && !escapeIsTaken(event.target)
    }
    const after = (event: KeyboardEvent) => {
      if (mine && !event.defaultPrevented) back()
      mine = false
    }
    window.addEventListener('keydown', before, { capture: true })
    window.addEventListener('keydown', after)
    return () => {
      window.removeEventListener('keydown', before, { capture: true })
      window.removeEventListener('keydown', after)
      openGroups.splice(openGroups.indexOf(me), 1)
    }
  }, [paged, back])

  const rowsState = paneState(panes, ROWS)
  usePaneMotion(rows, rowsState, panes.forward, () => exited(ROWS), 'shown')

  const seen = useRef(ROWS)
  useLayoutEffect(() => {
    const el = box.current
    if (!el || seen.current === panes.current) return
    seen.current = panes.current
    // A page opened from a row far down starts at its top.
    if (panes.current !== ROWS && el.getBoundingClientRect().top < pageTopEdge(el)) {
      root.current?.scrollIntoView({ block: 'start', behavior: 'auto' })
    }
    const out = el.querySelector<HTMLElement>('[data-leaving]')
    if (!out || reduceMotion() || typeof el.animate !== 'function') return
    const grow = el.animate([{ height: `${out.offsetHeight}px` }, { height: `${el.offsetHeight}px` }], {
      duration: pacedMs(DUR.slide),
      easing: EASE_MOVE_CSS,
    })
    return () => grow.cancel()
  }, [panes])

  // Back at the rows, the one that has the focus again is in sight.
  const wasPaged = useRef(false)
  useEffect(() => {
    if (wasPaged.current === paged) return
    wasPaged.current = paged
    if (paged) return
    const frame = requestAnimationFrame(() => {
      const at = document.activeElement
      if (at && rows.current?.contains(at)) at.scrollIntoView({ block: 'nearest' })
    })
    return () => cancelAnimationFrame(frame)
  }, [paged])

  const api = useMemo<SettingsGroupApi>(
    () => ({ pages, heading, ...panes, show: move, hide, closeFor, register, forget, exited }),
    [pages, heading, panes, move, hide, closeFor, register, forget, exited],
  )

  return (
    <section ref={root} id={`section-${def.id}`} className="settings-group" aria-labelledby={titleId}>
      <div className="settings-group-head">
        <Icon size={20} className="settings-group-icon" aria-hidden />
        <h2 id={titleId} className="settings-section-title">
          {renderLabel(def.title)}
        </h2>
        <div className="settings-group-end">
          {def.device && (
            <span className="settings-group-device">
              <IconDeviceMobile size={16} aria-hidden />
              <Trans>This device</Trans>
            </span>
          )}
          {/* They belong to the rows, so they wait while a page covers those. */}
          <div className="settings-group-tools" inert={paged}>
            <div ref={setHeading} className="settings-group-slot" />
            {actions}
          </div>
        </div>
      </div>
      {note && (
        <div className="settings-section-desc">
          <SettingsHelp>{note}</SettingsHelp>
        </div>
      )}
      <Panel p={0}>
        <div ref={box} className="settings-group-panes">
          <SettingsGroupContext value={api}>
            <SettingsAwayContext value={paged}>
              <div ref={rows} className="settings-group-rows" {...paneProps(rowsState)}>
                {children}
              </div>
            </SettingsAwayContext>
          </SettingsGroupContext>
          <div ref={setPages} />
        </div>
      </Panel>
    </section>
  )
}

/** Where one entry's card stands in a `SettingsGroup`, and how. Nothing for an entry the account may not see. */
export function SettingsPlace({
  entry,
  as,
  children,
}: {
  entry: string
  as: Exclude<SettingsPlaceKind, 'card'>
  children: ReactNode
}) {
  const shown = useContext(SettingsShownContext)
  const away = useContext(SettingsAwayContext)
  const place = useMemo(() => {
    const inside = new Set(SETTINGS_ENTRIES.filter((e) => e.within === entry).map((e) => e.id))
    return { entry, as, owns: (id: string) => id === entry || inside.has(id) }
  }, [entry, as])
  if (shown && !shown.has(entry)) return null
  return (
    <div className="settings-place" data-as={as} id={away ? undefined : `setting-${entry}`}>
      <SettingsPlaceContext value={place}>
        <UnsavedOf entry={entry}>{children}</UnsavedOf>
      </SettingsPlaceContext>
    </div>
  )
}

/** A page of the group, drawn beside its rows. It stays mounted while it is hidden. */
export function SettingsPane({ paneKey, id, children }: { paneKey: string; id?: string; children: ReactNode }) {
  const group = useContext(SettingsGroupContext)
  const ref = useRef<HTMLDivElement>(null)
  const state = group ? paneState(group, paneKey) : 'away'
  usePaneMotion(ref, state, group?.forward ?? true, () => group?.exited(paneKey), 'away')
  if (!group?.pages) return null
  // Not Mantine's Portal: that draws one step later, after the focus has looked for the page's Back button.
  return createPortal(
    <div ref={ref} className="settings-group-page" id={state === 'shown' ? id : undefined} {...paneProps(state)}>
      <SettingsAwayContext value={state !== 'shown'}>{children}</SettingsAwayContext>
    </div>,
    group.pages,
  )
}

/**
 * A `summary` that is true or not there: a bar while its settings load, and "Couldn't load" when that failed.
 * The page behind the row then has the error with Retry.
 */
export function SettingsSummary({ query, children }: { query: ListQuery; children: () => ReactNode }) {
  const phase = listState(query)
  if (phase === 'pending') return <Skeleton component="span" className="settings-summary-wait" aria-hidden />
  if (phase === 'offline') return <Trans>Not available offline</Trans>
  if (phase === 'error') {
    return (
      <span className="settings-summary-failed">
        <Trans>Couldn't load</Trans>
      </span>
    )
  }
  return children()
}
