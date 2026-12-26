import { useContext, useId, useLayoutEffect, useMemo, useRef, type ReactNode } from 'react'
import { Stack } from '@mantine/core'
import { SettingsFocusContext } from '../../pages/settings/newSettings'
import { quietly } from '../ui/drillMotion'
import { DrillPanes } from '../ui/DrillPanes'
import { SettingsDrillPageContext, SettingsPaneContext, useDrillBack } from './settingsPlace'
import { useDrillTargets, type DrillTargets } from './settingsTarget'

export { SETTINGS_TARGET_EVENT } from './settingsTarget'

export interface SettingsDrillProps<P extends string = string> extends DrillTargets<P> {
  page: P
  depth: number
  children: ReactNode
}

/** The one page that has all of these settings, if there is one. */
function sharedPage<P extends string>(ids: ReadonlySet<string>, pages: DrillTargets<P>['targetPages']): P | undefined {
  const on = new Set([...ids].map((id) => pages?.[id]))
  return on.size === 1 ? [...on][0] : undefined
}

/**
 * A drill in a card reduced to some of its settings (`SettingsFocusContext`). Find opens the page they
 * are all on. With the first page on screen and nothing marked there, all of it shows, since the way to
 * them is one of its rows.
 */
function useDrillFocus<P extends string>(page: P, depth: number, { targetPages, onTarget, onTargetPage }: DrillTargets<P>, goBack: () => void) {
  const focus = useContext(SettingsFocusContext)
  const root = useRef<HTMLDivElement>(null)
  const still = useRef(false)
  const opened = useRef<P>(undefined)
  const wanted = focus?.why === 'find' && focus.ids ? sharedPage(focus.ids, targetPages) : undefined
  useLayoutEffect(() => {
    still.current = false
  }, [page])
  useLayoutEffect(() => {
    const last = opened.current
    opened.current = wanted
    if (wanted === page || (wanted === undefined && last !== page)) return
    still.current = true
    quietly(() => (wanted === undefined ? (onTarget ?? goBack)() : onTargetPage?.(wanted)))
    // Only when what Find looks for changes: a page the reader chose stays.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [wanted])
  const inner = depth === 0 && [...(focus?.ids ?? [])].some((id) => targetPages?.[id] !== undefined)
  useLayoutEffect(() => {
    const el = root.current
    if (!el || !inner || el.querySelector('[data-new-control]')) return
    el.setAttribute('data-new-control', '')
    return () => el.removeAttribute('data-new-control')
  })
  return { root, still }
}

/** On a page of a drill: shown as a whole in a card reduced to some of its settings, since opening it says so. */
export function useDrillPageMark() {
  return useContext(SettingsFocusContext)?.ids ? { 'data-new-control': '' } : {}
}

/**
 * Drill rows inside a Settings card: rows that show a setting's current value on the first page,
 * each opening a page of fields that slides in. The card's own Save covers every page.
 */
export function SettingsDrill<P extends string>({ page, depth, children, ...targets }: SettingsDrillProps<P>) {
  useDrillTargets(page, targets)

  // On a page of a group, Back goes through the drill's pages before it closes that page.
  const pane = useContext(SettingsPaneContext)
  const id = useId()
  const { current: pageBack, register } = useDrillBack()
  const toFirst = useRef(targets.onTarget)
  toFirst.current = targets.onTarget
  useLayoutEffect(() => {
    if (!pane || !(pageBack.current ?? toFirst.current)) return
    pane.report(id, depth, () => (pageBack.current ?? toFirst.current)?.())
    return () => pane.report(id, 0, () => {})
  }, [pane, id, depth, pageBack])
  const forPages = useMemo(() => ({ register }), [register])
  const { root, still } = useDrillFocus(page, depth, targets, () => pageBack.current?.())

  return (
    <div ref={root} className="settings-drill">
      <SettingsDrillPageContext value={forPages}>
        <DrillPanes page={page} depth={depth} bleed={6} still={still.current}>
          {children}
        </DrillPanes>
      </SettingsDrillPageContext>
    </div>
  )
}

/** The fields on one drill page, inset to line up with the card's other controls. */
export function SettingsDrillPage({ children, ...attrs }: { children: ReactNode; 'data-new-control'?: string }) {
  const mark = useDrillPageMark()
  return (
    <Stack gap="md" className="settings-drill-page" {...mark} {...attrs}>
      {children}
    </Stack>
  )
}
