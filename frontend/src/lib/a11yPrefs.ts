import { useSyncExternalStore } from 'react'

export interface A11yPrefs {
  reduceMotion: 'system' | 'always'; contrast: 'system' | 'on' | 'off'; transparency: 'system' | 'reduce';
  palette: 'standard' | 'redgreen' | 'blueyellow'; largeTargets: boolean; underlineLinks: boolean; textScale: TextScale;
  readableFont: boolean; wideSpacing: boolean; toastTiming: 'standard' | 'longer' | 'persist';
}
export const TEXT_SCALES = [100, 125, 150, 175, 200] as const
export type TextScale = (typeof TEXT_SCALES)[number]
export const A11Y_DEFAULTS: A11yPrefs = {
  reduceMotion: 'system', contrast: 'system', transparency: 'system', palette: 'standard', largeTargets: false, underlineLinks: false,
  textScale: 100, readableFont: false, wideSpacing: false, toastTiming: 'standard',
}
const STORAGE_KEY = 'maki-a11y'
const CHOICES: { [K in keyof A11yPrefs]: readonly A11yPrefs[K][] } = {
  reduceMotion: ['system', 'always'], contrast: ['system', 'on', 'off'], transparency: ['system', 'reduce'],
  palette: ['standard', 'redgreen', 'blueyellow'], largeTargets: [false, true], underlineLinks: [false, true], textScale: TEXT_SCALES,
  readableFont: [false, true], wideSpacing: [false, true], toastTiming: ['standard', 'longer', 'persist'],
}
const QUERIES = { motion: '(prefers-reduced-motion: reduce)', contrast: '(prefers-contrast: more)', transparency: '(prefers-reduced-transparency: reduce)' } as const

function readStored(fallback: A11yPrefs = A11Y_DEFAULTS): A11yPrefs {
  const prefs = { ...A11Y_DEFAULTS }
  try {
    const raw = localStorage.getItem(STORAGE_KEY)
    const parsed: unknown = raw ? JSON.parse(raw) : null
    if (parsed && typeof parsed === 'object') {
      for (const key of Object.keys(CHOICES) as (keyof A11yPrefs)[]) {
        const value = (parsed as Record<string, unknown>)[key]
        if ((CHOICES[key] as readonly unknown[]).includes(value)) (prefs as Record<string, unknown>)[key] = value
      }
    }
  } catch { return { ...fallback } }
  return prefs
}
let current = readStored()
const listeners = new Set<() => void>()

function notify() { for (const listener of listeners) listener() }

function subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener) } }
export const getA11yPrefs = (): A11yPrefs => current
const matches = (query: string) => typeof window !== 'undefined' && window.matchMedia(query).matches
export const reduceMotion = () => current.reduceMotion === 'always' || matches(QUERIES.motion)

export function setA11yPref<K extends keyof A11yPrefs>(key: K, value: A11yPrefs[K]) {
  current = { ...readStored(current), [key]: value }
  const changed = Object.fromEntries((Object.keys(current) as (keyof A11yPrefs)[]).filter((k) => current[k] !== A11Y_DEFAULTS[k]).map((k) => [k, current[k]]))
  try {
    if (Object.keys(changed).length === 0) localStorage.removeItem(STORAGE_KEY)
    else localStorage.setItem(STORAGE_KEY, JSON.stringify(changed))
  } catch {
  }
  applyA11yAttributes()
  notify()
}

export function reloadA11yPrefs() { current = readStored(); applyA11yAttributes(); notify() }
let readableFontRequested = false

export function applyA11yAttributes(root: HTMLElement = document.documentElement) {
  const set = (name: string, value: string | false) => {
    if (value === false) { if (name in root.dataset) delete root.dataset[name] } else if (root.dataset[name] !== value) { root.dataset[name] = value }
  }
  const prefs = current
  set('reduceMotion', reduceMotion() ? '' : false)
  set('contrast', prefs.contrast === 'on' || (prefs.contrast === 'system' && matches(QUERIES.contrast)) ? 'more' : false)
  set( 'transparency', prefs.transparency === 'reduce' || matches(QUERIES.transparency) ? 'reduce' : false)
  set('cvd', prefs.palette === 'standard' ? false : prefs.palette)
  set('targets', prefs.largeTargets ? 'large' : false)
  set('links', prefs.underlineLinks ? 'underline' : false)
  set('textScale', prefs.textScale === 100 ? false : String(prefs.textScale))
  set('font', prefs.readableFont ? 'readable' : false)
  set('textSpacing', prefs.wideSpacing ? 'wide' : false)
  if (prefs.readableFont && !readableFontRequested) {
    readableFontRequested = true
    void import('@fontsource-variable/atkinson-hyperlegible-next').catch(() => { readableFontRequested = false })
  }
}

export function watchSystemA11y(): () => void {
  const lists = Object.values(QUERIES).map((q) => window.matchMedia(q))
  const onChange = () => { applyA11yAttributes(); notify() }
  const onStorage = (event: StorageEvent) => { if (event.key === STORAGE_KEY || event.key === null) reloadA11yPrefs() }
  for (const list of lists) list.addEventListener('change', onChange)
  window.addEventListener('storage', onStorage)
  return () => {
    for (const list of lists) list.removeEventListener('change', onChange)
    window.removeEventListener('storage', onStorage)
  }
}

export function useA11yPrefs(): A11yPrefs { return useSyncExternalStore(subscribe, getA11yPrefs) }

export function useA11yPref<K extends keyof A11yPrefs>(key: K): [A11yPrefs[K], (value: A11yPrefs[K]) => void] {
  const prefs = useA11yPrefs()
  return [prefs[key], (value) => setA11yPref(key, value)]
}

function subscribeMotion(listener: () => void) {
  const list = window.matchMedia(QUERIES.motion)
  list.addEventListener('change', listener)
  const off = subscribe(listener)
  return () => { list.removeEventListener('change', listener); off() }
}

export function useReduceMotion(): boolean { return useSyncExternalStore(subscribeMotion, reduceMotion) }

export function toastDuration(requested: number, floor = 0): number {
  const base = Math.max(requested, floor)
  if (current.toastTiming === 'persist') return Infinity
  if (current.toastTiming === 'longer') return base * 2.5
  return base
}
