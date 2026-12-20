import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useCallback, useEffect, useMemo, useRef } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, currentSession } from '../api/client'

export const isMac = () =>
  typeof navigator !== 'undefined' && /Mac|iPhone|iPad|iPod/i.test(navigator.platform || navigator.userAgent)
export type ShortcutGroup = 'pages' | 'autoScroll' | 'layout' | 'other' | 'app'
export interface ShortcutAction { id: string; group: ShortcutGroup; label: MessageDescriptor; keys: string[] }
export const SHORTCUT_ACTIONS = [
  { id: 'reader.next', group: 'pages', label: msg`Next page`, keys: ['Forward'] }, { id: 'reader.previous', group: 'pages', label: msg`Previous page`, keys: ['Back'] },
  { id: 'reader.screenDown', group: 'pages', label: msg`Scroll down or next page`, keys: ['Space', 'PageDown'] },
  { id: 'reader.screenUp', group: 'pages', label: msg`Scroll up or previous page`, keys: ['Shift+Space', 'PageUp'] },
  { id: 'reader.first', group: 'pages', label: msg`First page`, keys: ['Home'] }, { id: 'reader.last', group: 'pages', label: msg`Last page`, keys: ['End'] },
  { id: 'reader.autoScroll', group: 'autoScroll', label: msg`Auto-scroll on or off`, keys: ['a'] },
  { id: 'reader.autoScrollSlower', group: 'autoScroll', label: msg`Auto-scroll slower`, keys: ['['] },
  { id: 'reader.autoScrollFaster', group: 'autoScroll', label: msg`Auto-scroll faster`, keys: [']'] },
  { id: 'reader.single', group: 'layout', label: msg`Single page`, keys: ['1'] }, { id: 'reader.double', group: 'layout', label: msg`Double page`, keys: ['2'] },
  { id: 'reader.continuous', group: 'layout', label: msg`Continuous`, keys: ['3'] }, { id: 'reader.direction', group: 'layout', label: msg`Switch reading direction`, keys: ['d'] },
  { id: 'reader.crop', group: 'layout', label: msg`Crop borders on or off`, keys: ['c'] },
  { id: 'reader.enhance', group: 'layout', label: msg`Always enhance on or off`, keys: ['e'] }, { id: 'reader.zoomIn', group: 'layout', label: msg`Zoom in`, keys: ['+', '='] },
  { id: 'reader.zoomOut', group: 'layout', label: msg`Zoom out`, keys: ['-'] }, { id: 'reader.zoomReset', group: 'layout', label: msg`Reset zoom`, keys: ['0'] },
  { id: 'reader.fullscreen', group: 'other', label: msg`Full screen`, keys: ['f'] }, { id: 'reader.thumbnails', group: 'other', label: msg`Page thumbnails`, keys: ['t'] },
  { id: 'reader.bookmark', group: 'other', label: msg`Bookmark this page`, keys: ['b'] },
  { id: 'reader.previousBookmark', group: 'other', label: msg`Previous bookmark`, keys: [',', '<'] },
  { id: 'reader.nextBookmark', group: 'other', label: msg`Next bookmark`, keys: ['.', '>'] },
  { id: 'reader.compare', group: 'other', label: msg`Hold to see the original page`, keys: ['h'] },
  { id: 'reader.shortcuts', group: 'other', label: msg`Show or hide keyboard shortcuts`, keys: ['?'] },
  { id: 'app.search', group: 'app', label: msg`Open search`, keys: isMac() ? ['Mod+k', 'Ctrl+k'] : ['Mod+k'] },
] as const satisfies readonly ShortcutAction[]
export type ShortcutActionId = (typeof SHORTCUT_ACTIONS)[number]['id']
export const SHORTCUT_GROUPS: ShortcutGroup[] = ['pages', 'autoScroll', 'layout', 'other', 'app']
export const SHORTCUT_GROUP_LABELS: Record<ShortcutGroup, MessageDescriptor> = {
  pages: msg`Turning pages`, autoScroll: msg`Auto-scroll`, layout: msg`Layout`, other: msg`Everything else`, app: msg`Outside the reader`,
}

export function actionLabel(id: ShortcutActionId): MessageDescriptor { return SHORTCUT_ACTIONS.find((action) => action.id === id)!.label }
export const MAX_KEYS_PER_ACTION = 3
const MODIFIER_KEYS = new Set(['Shift', 'Control', 'Alt', 'AltGraph', 'Meta', 'OS', 'CapsLock', 'NumLock', 'Fn', 'Hyper', 'Super'])
export const MODIFIER_ORDER = ['Mod', 'Ctrl', 'Meta', 'Alt', 'Shift'] as const
type Modifier = (typeof MODIFIER_ORDER)[number]
export type ShortcutBindings = Record<ShortcutActionId, string[]>
export type ShortcutOverrides = Partial<Record<ShortcutActionId, string[]>>
const DEFAULTS = Object.fromEntries(SHORTCUT_ACTIONS.map((action) => [action.id, [...action.keys]])) as ShortcutBindings

export function defaultKeys(id: ShortcutActionId): string[] { return DEFAULTS[id] }

export function parseCombo(combo: string): { mods: Set<Modifier>; key: string } {
  const mods = new Set<Modifier>()
  let rest = combo
  for (;;) {
    const match = /^(Mod|Ctrl|Meta|Alt|Shift)\+(.+)$/.exec(rest)
    if (!match) break
    mods.add(match[1] as Modifier)
    rest = match[2]
  }
  return { mods, key: rest }
}

function joinCombo(mods: Set<Modifier>, key: string): string { return [...MODIFIER_ORDER.filter((mod) => mods.has(mod)), key].join('+') }
const isLetter = (key: string) => key.length === 1 && key.toLowerCase() !== key.toUpperCase()

function eventKey(event: KeyboardEvent): string | null {
  const key = event.key
  if (!key || key === 'Dead' || key === 'Unidentified' || MODIFIER_KEYS.has(key)) return null
  if (key === ' ') return 'Space'
  return key.length === 1 ? key.toLowerCase() : key
}

export function comboFromEvent(event: KeyboardEvent): string | null {
  const key = eventKey(event)
  if (!key) return null
  const mods = new Set<Modifier>()
  const altGraph = event.getModifierState?.('AltGraph') ?? false
  const mac = isMac()
  if (!altGraph) {
    if (mac ? event.metaKey : event.ctrlKey) mods.add('Mod')
    if (mac ? event.ctrlKey : event.metaKey) mods.add(mac ? 'Ctrl' : 'Meta')
    if (event.altKey) mods.add('Alt')
  }
  if (event.shiftKey && (key.length > 1 || isLetter(key))) mods.add('Shift')
  return joinCombo(mods, key)
}

export function hasCommandModifier(combo: string): boolean {
  const { mods } = parseCombo(combo)
  return mods.has('Mod') || mods.has('Ctrl') || mods.has('Meta') || (mods.has('Alt') && !isMac())
}
const SIDE_ARROWS = new Set(['ArrowLeft', 'ArrowRight'])
const READING_ARROWS = new Set(['Forward', 'Back'])

export function isSideArrow(combo: string): boolean { return SIDE_ARROWS.has(parseCombo(combo).key) }

export function isReadingArrow(combo: string): boolean { return READING_ARROWS.has(parseCombo(combo).key) }

export function comboForAction(id: ShortcutActionId, combo: string): string {
  if (id !== 'reader.next' && id !== 'reader.previous') return combo
  const { mods, key } = parseCombo(combo)
  if (!SIDE_ARROWS.has(key)) return combo
  return joinCombo(mods, id === 'reader.next' ? 'Forward' : 'Back')
}

function clashesWith(combo: string): string[] {
  const { mods, key } = parseCombo(combo)
  if (SIDE_ARROWS.has(key)) return [combo, joinCombo(mods, 'Forward'), joinCombo(mods, 'Back')]
  if (READING_ARROWS.has(key)) return [combo, joinCombo(mods, 'ArrowLeft'), joinCombo(mods, 'ArrowRight')]
  return [combo]
}
export interface ShortcutHolder { id: ShortcutActionId; combo: string }

export function holdersOf(bindings: ShortcutBindings, combo: string, except: ShortcutActionId): ShortcutHolder[] {
  const clashes = clashesWith(combo)
  return SHORTCUT_ACTIONS.flatMap((action) => action.id === except ? [] : bindings[action.id].filter((held) => clashes.includes(held)).map((held) => ({ id: action.id, combo: held })))
}

export function assignKeys(bindings: ShortcutBindings, id: ShortcutActionId, keys: string[]): { next: ShortcutBindings; moved: ShortcutHolder[] } {
  const next = { ...bindings, [id]: keys }
  const moved = keys.flatMap((combo) => holdersOf(next, combo, id))
  for (const { id: holder, combo } of moved) next[holder] = next[holder].filter((key) => key !== combo)
  return { next, moved }
}

export function resolveBindings(overrides: ShortcutOverrides | undefined): ShortcutBindings {
  const resolved = { ...DEFAULTS }
  if (!overrides) return resolved
  for (const action of SHORTCUT_ACTIONS) {
    const keys = overrides[action.id]
    if (Array.isArray(keys)) resolved[action.id] = keys
  }
  return resolved
}

export function toOverrides(bindings: ShortcutBindings): ShortcutOverrides {
  const overrides: ShortcutOverrides = {}
  for (const action of SHORTCUT_ACTIONS) {
    const keys = bindings[action.id]
    const defaults = DEFAULTS[action.id]
    if (keys.length !== defaults.length || keys.some((key, i) => key !== defaults[i])) overrides[action.id] = keys
  }
  return overrides
}

export function actionFor(map: Map<string, ShortcutActionId>, combo: string): ShortcutActionId | undefined {
  const action = map.get(combo)
  if (action) return action
  const { mods, key } = parseCombo(combo)
  if (!mods.has('Shift') || key.length === 1) return undefined
  mods.delete('Shift')
  return map.get(joinCombo(mods, key))
}

export function buildKeyMap(bindings: ShortcutBindings, rtl: boolean): Map<string, ShortcutActionId> {
  const map = new Map<string, ShortcutActionId>()
  for (const action of SHORTCUT_ACTIONS) {
    for (const combo of bindings[action.id]) {
      const { mods, key } = parseCombo(combo)
      const pressed = READING_ARROWS.has(key) ? joinCombo(mods, (key === 'Forward') === rtl ? 'ArrowLeft' : 'ArrowRight') : combo
      if (!map.has(pressed)) map.set(pressed, action.id)
    }
  }
  return map
}

export function ariaKeyShortcuts(combos: string[]): string {
  return combos .filter((combo) => !READING_ARROWS.has(parseCombo(combo).key))
    .map((combo) => {
      const { mods, key } = parseCombo(combo)
      const names: string[] = []
      if (mods.has('Mod')) names.push(isMac() ? 'Meta' : 'Control')
      if (mods.has('Ctrl')) names.push('Control')
      if (mods.has('Meta')) names.push('Meta')
      if (mods.has('Alt')) names.push('Alt')
      if (mods.has('Shift')) names.push('Shift')
      names.push(key === '+' ? 'Plus' : key === 'Space' ? 'Space' : key.length === 1 ? key.toUpperCase() : key)
      return names.join('+')
    })
    .join(' ')
}
interface ShortcutSettings { bindings: ShortcutOverrides }
export const SHORTCUTS_KEY = ['settings', 'shortcuts']

export function useShortcutSettings() { return useQuery({ queryKey: SHORTCUTS_KEY, queryFn: () => api<ShortcutSettings>('/settings/shortcuts'), staleTime: Infinity }) }
const SAVE_SCOPE = 'settings/shortcuts'

export function useSaveShortcutSettings() {
  const queryClient = useQueryClient()
  const othersPending = () => queryClient.isMutating({ predicate: (m) => m.options.scope?.id === SAVE_SCOPE }) > 1
  const mutation = useMutation({
    scope: { id: SAVE_SCOPE },
    mutationFn: async ({ bindings, session }: { bindings: ShortcutOverrides; session: number }) => {
      if (session !== currentSession()) throw new Error('The session that made this change has ended')
      return api<ShortcutSettings>('/settings/shortcuts', { method: 'PUT', body: JSON.stringify({ bindings }) })
    },
    onMutate: async ({ bindings }) => { await queryClient.cancelQueries({ queryKey: SHORTCUTS_KEY }); queryClient.setQueryData<ShortcutSettings>(SHORTCUTS_KEY, { bindings }) },
    onError: (_error, { session }) => { if (session === currentSession() && !othersPending()) void queryClient.invalidateQueries({ queryKey: SHORTCUTS_KEY }) },
    onSuccess: (saved, { session }) => { if (session === currentSession() && !othersPending()) queryClient.setQueryData(SHORTCUTS_KEY, saved) },
  })
  const { mutate } = mutation
  return useCallback(
    (bindings: ShortcutOverrides, { onError }: { onError?: () => void } = {}) => {
      const session = currentSession()
      mutate({ bindings, session }, { onError: () => session === currentSession() && onError?.() })
    },
    [mutate],
  )
}

export function useShortcutBindings(): ShortcutBindings { const { data } = useShortcutSettings(); return useMemo(() => resolveBindings(data?.bindings), [data]) }

function isTyping(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) return false
  return ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName) || target.isContentEditable
}
const CONTROLS = 'button, a, [role="button"], [role="slider"], [role="menuitem"], [role="option"], [role="tab"], summary'

export function pressesControl(target: EventTarget | null, combo: string): boolean {
  const { key } = parseCombo(combo)
  if (key !== 'Space' && key !== 'Enter') return false
  return target instanceof HTMLElement && Boolean(target.closest(CONTROLS))
}

export function useShortcut(id: ShortcutActionId, handler: () => void, { inFields = false } = {}) {
  const keys = useShortcutBindings()[id]
  const latest = useRef(handler)
  latest.current = handler
  useEffect(() => {
    if (keys.length === 0) return
    const onKey = (event: KeyboardEvent) => {
      if (event.defaultPrevented || event.repeat) return
      const combo = comboFromEvent(event)
      if (!combo || !keys.includes(combo)) return
      if (isTyping(event.target) && !(inFields && hasCommandModifier(combo))) return
      if (pressesControl(event.target, combo)) return
      event.preventDefault()
      latest.current()
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [inFields, keys])
}
