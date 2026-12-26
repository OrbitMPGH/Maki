import { createContext, useLayoutEffect, useRef, type ReactNode, type RefObject } from 'react'
import { reduceMotion } from '../../lib/a11yPrefs'
import { slideIn, slideOut } from '../ui/drillMotion'

/** What the nearest place wants from a card. */
export type SettingsPlaceKind =
  /** Heading above, its own panel. The only one outside a `SettingsGroup`. */
  | 'card'
  /** Its rows stand directly in the group's panel, no heading. */
  | 'rows'
  /** One row with icon, title and value. The content opens as a page of the group. */
  | 'page'
  /** One row; the content opens in place under it. For a form, an account, a profile. */
  | 'fold'

/** The entries this account may see on the tab. Null outside the Settings page: everything shows. */
export const SettingsShownContext = createContext<ReadonlySet<string> | null>(null)

export interface SettingsPlaceInfo {
  entry: string
  as: Exclude<SettingsPlaceKind, 'card'>
  /** The entry itself, or a setting inside it. */
  owns: (id: string) => boolean
}
/** Read by the one `SettingsSection` a place holds, which sets it back to null for its content. */
export const SettingsPlaceContext = createContext<SettingsPlaceInfo | null>(null)

/** What a group can ask of the page that is open. */
export interface PaneControls {
  entry: string
  /** How many pages Back goes through inside it before it closes. */
  steps: number
  /** One page back. For a drill that is the way out as well. */
  back?: () => void
  /** Straight out without moving the focus. Only a drill has it: its page is state of the card, not of the group. */
  leave?: () => void
}

/** The key of the group's own rows among its pages. */
export const ROWS = ''

export interface SettingsGroupApi {
  /** Where pages are drawn, and where the heading takes what a card has for it. Null on the first render. */
  pages: HTMLElement | null
  heading: HTMLElement | null
  current: string
  leaving: string | null
  /** The last change went to a deeper page. */
  forward: boolean
  show: (key: string) => void
  /** Back to the rows, if this page is the open one. */
  hide: (key: string) => void
  /** Closes a page of another card, so this card's rows are in sight. */
  closeFor: (entry: string) => void
  register: (key: string, controls: PaneControls) => void
  forget: (key: string) => void
  exited: (key: string) => void
}
export const SettingsGroupContext = createContext<SettingsGroupApi | null>(null)

/** Inside a pane that isn't the one on screen. Its rows then give their `setting-{id}` anchors away. */
export const SettingsAwayContext = createContext(false)

export interface SettingsDrillHost {
  place: SettingsPlaceInfo
  /** The card's Save, Discard and what they are about, for the head of the page. */
  saveLine: ReactNode
}
/** Given by a card that stands as `rows`: its `SettingsRowsDrill` opens its pages in the group. */
export const SettingsDrillHostContext = createContext<SettingsDrillHost | null>(null)

/** Given by an open page of a group: a drill inside it says how deep it is, so Back walks it first. */
export const SettingsPaneContext = createContext<{ report: (drill: string, depth: number, back: () => void) => void } | null>(null)

/** Given by a drill to its pages. */
export const SettingsDrillPageContext = createContext<{
  /** The page's own way back. Returns the undo. */
  register: (onBack: () => void) => () => void
  /** The page is one of the group's: its head sticks and carries the card's Save. */
  hosted?: boolean
  saveLine?: ReactNode
} | null>(null)

/** Keeps the latest `onBack` of the page a drill shows. */
export function useDrillBack() {
  const current = useRef<(() => void) | null>(null)
  const register = useRef((onBack: () => void) => {
    current.current = onBack
    return () => {
      if (current.current === onBack) current.current = null
    }
  }).current
  return { current, register }
}

export type PaneState = 'shown' | 'leaving' | 'away'

export const paneState = ({ current, leaving }: Pick<SettingsGroupApi, 'current' | 'leaving'>, key: string): PaneState =>
  current === key ? 'shown' : leaving === key ? 'leaving' : 'away'

export const paneProps = (state: PaneState) => ({
  hidden: state === 'away',
  inert: state !== 'shown',
  'data-leaving': state === 'leaving' || undefined,
})

/** Slides a pane in and out as `DrillPanes` does its pages. The pane itself stays mounted. */
export function usePaneMotion(ref: RefObject<HTMLElement | null>, state: PaneState, forward: boolean, onExited: () => void, start: PaneState) {
  const was = useRef(start)
  const latest = useRef({ forward, onExited })
  latest.current = { forward, onExited }
  useLayoutEffect(() => {
    const el = ref.current
    if (!el || was.current === state) return
    was.current = state
    const dir = latest.current.forward ? 1 : -1
    const done = () => latest.current.onExited()
    if (state === 'leaving') {
      if (!reduceMotion()) return slideOut(el, dir, done)
      done()
    } else if (state === 'shown' && !reduceMotion()) return slideIn(el, dir)
  }, [ref, state])
}
