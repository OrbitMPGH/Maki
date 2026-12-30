import { createContext, useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { flushSync } from 'react-dom'
import { MantineProvider, type MantineColorSchemeManager } from '@mantine/core'
import { msg } from '@lingui/core/macro'
import { useLingui } from '@lingui/react'
import type { MessageDescriptor } from '@lingui/core'
import {
  accentSwatch,
  accents,
  createAppTheme,
  cssVariablesResolver,
  groundRamp,
  grounds,
  type ThemeLabels,
} from './theme'
import { applyA11yAttributes, reduceMotion, watchSystemA11y } from './lib/a11yPrefs'
import { syncMotionPace } from './lib/motionPrefs'
import { afterPaint } from './lib/afterPaint'

/**
 * Appearance is two independent choices. A background is a dark surface ramp, the light theme, or
 * the OS setting; an accent is the brand colour on top. Either can change without the other, and
 * both persist in localStorage.
 *
 * `label` is a descriptor, not a string: these tables are built once when the module loads, so a
 * rendered string here would be stuck in whichever language was active at that moment. Render
 * with `useLabel()`. `id` is persisted in localStorage and must stay exactly as it is.
 */
export interface BackgroundOption {
  id: string
  label: MessageDescriptor
  /** `system` follows the OS light/dark setting and changes with it live. */
  scheme: 'dark' | 'light' | 'system'
  /** Surface ramp key in theme.ts `grounds`, used while the scheme resolves to dark. */
  ground: keyof typeof grounds
  /** Colours for the picker's preview tile, taken from this ground's theme.css block. */
  preview: (accentHex: string) => BackgroundPreview
}

/** CSS backgrounds for a picker tile: page ground, sidebar strip, a card with its border and ink. */
export interface BackgroundPreview {
  ground: string
  side?: string
  sideEdge?: string
  surface: string
  border: string
  ink?: string
  accent: string
}

export interface AccentOption {
  id: keyof typeof accents
  label: MessageDescriptor
  /** The accent's primary shade, also the hex that background previews derive from. */
  swatch: string
}

const mix = (hex: string, pct: number, toward: string) => `color-mix(in srgb, ${hex} ${pct}%, ${toward})`
const between = (a: string, b: string) => `color-mix(in srgb, ${a}, ${b})`

/** A plain ramp, with the sidebar strip halfway between the page and the card. */
function ramp(ground: string, surface: string, border: string, ink: string, accent: string): BackgroundPreview {
  return { ground, side: between(ground, surface), surface, border, ink, accent }
}

const lightAccent = (accentHex: string) => mix(accentHex, 85, '#000000')

export const BACKGROUNDS: BackgroundOption[] = [
  {
    id: 'tinted',
    label: msg`Tinted black`,
    scheme: 'dark',
    ground: 'tinted',
    preview: (a) => ramp(mix('#0b0b0b', 96, a), mix('#1b1b1b', 96, a), mix('#303030', 96, a), '#dee2e6', a),
  },
  {
    id: 'cover',
    label: msg`Cover tint`,
    scheme: 'dark',
    ground: 'cover',
    preview: (a) => ({
      ground: 'linear-gradient(135deg, #2a1a17 0 33%, #161d29 33% 66%, #192417 66%)',
      side: 'rgba(0, 0, 0, 0.25)',
      surface: mix('#1b1b1b', 94, a),
      border: mix('#303030', 93, a),
      ink: '#dee2e6',
      accent: a,
    }),
  },
  {
    id: 'night',
    label: msg`Night`,
    scheme: 'dark',
    ground: 'night',
    preview: (a) => ramp('#0b0d13', '#161922', '#262b36', '#dee2e6', a),
  },
  {
    id: 'charcoal',
    label: msg`Charcoal`,
    scheme: 'dark',
    ground: 'charcoal',
    preview: (a) => ramp('#0f0f0f', '#181818', '#2a2a2a', '#e3e1dc', a),
  },
  {
    id: 'moss',
    label: msg`Moss`,
    scheme: 'dark',
    ground: 'moss',
    preview: (a) => ramp('#0e100e', '#1b1e1b', '#2e332e', '#dee2e6', a),
  },
  {
    id: 'oled',
    label: msg`OLED black`,
    scheme: 'dark',
    ground: 'ink',
    preview: (a) => {
      const border = mix('#2a2a2a', 88, a)
      return { ground: '#000000', side: '#000000', sideEdge: border, surface: '#000000', border, ink: '#dee2e6', accent: a }
    },
  },
  {
    id: 'light',
    label: msg`Light`,
    scheme: 'light',
    ground: 'tinted',
    preview: (a) => ramp('#f3f4fa', '#ffffff', '#e3e6f0', '#252a38', lightAccent(a)),
  },
  {
    id: 'paper',
    label: msg`Paper`,
    scheme: 'light',
    ground: 'paper',
    preview: (a) => ramp(mix('#efe9dd', 96, a), '#fbf8f1', '#e0d8c8', '#2c261f', lightAccent(a)),
  },
  {
    id: 'system',
    label: msg`Match system`,
    scheme: 'system',
    ground: 'tinted',
    preview: (a) => ({
      ground: `linear-gradient(135deg, #f3f4fa 50%, ${mix('#0b0b0b', 96, a)} 50%)`,
      surface: `linear-gradient(135deg, #ffffff 50%, ${mix('#1b1b1b', 96, a)} 50%)`,
      border: '#6b6f7a',
      accent: a,
    }),
  },
]

export const ACCENTS: AccentOption[] = [
  { id: 'blush', label: msg`Blush`, swatch: accentSwatch('blush') },
  { id: 'indigo', label: msg`Indigo`, swatch: accentSwatch('indigo') },
  { id: 'rose', label: msg`Rose`, swatch: accentSwatch('rose') },
  { id: 'emerald', label: msg`Emerald`, swatch: accentSwatch('emerald') },
  { id: 'amber', label: msg`Amber`, swatch: accentSwatch('amber') },
  { id: 'vermilion', label: msg`Vermilion`, swatch: accentSwatch('vermilion') },
  { id: 'teal', label: msg`Teal`, swatch: accentSwatch('teal') },
  { id: 'plum', label: msg`Plum`, swatch: accentSwatch('plum') },
]

const BACKGROUND_KEY = 'maki-background'
const ACCENT_KEY = 'maki-accent'
/** Pre-split storage: one preset id that bundled scheme and accent. Read once, then removed. */
const LEGACY_KEY = 'maki-theme'

// Nothing stored means the user never picked, so they follow the defaults. Stored ids are kept.
export const DEFAULT_BACKGROUND = 'tinted'
export const DEFAULT_ACCENT: AccentOption['id'] = 'blush'

// A returning user keeps exactly what they had: the old presets all sat on the night ground.
const LEGACY_PRESETS: Record<string, [background: string, accent: AccentOption['id']]> = {
  indigo: ['night', 'indigo'],
  rose: ['night', 'rose'],
  blush: ['night', 'blush'],
  emerald: ['night', 'emerald'],
  amber: ['night', 'amber'],
  light: ['light', 'indigo'],
  system: ['system', 'indigo'],
}

// Storage can be blocked or throw (private windows, cleared site data); the theme must still render.
function storageGet(key: string): string | null {
  try {
    return localStorage.getItem(key)
  } catch {
    return null
  }
}

function storageSet(key: string, value: string) {
  try {
    localStorage.setItem(key, value)
  } catch {
    // The choice still applies for this session.
  }
}

function readStored(): { background: string; accent: AccentOption['id'] } {
  const legacy = storageGet(LEGACY_KEY)
  if (legacy !== null) {
    try {
      localStorage.removeItem(LEGACY_KEY)
    } catch {
      // Nothing to clean up if storage is unavailable.
    }
    const mapped = Object.hasOwn(LEGACY_PRESETS, legacy) ? LEGACY_PRESETS[legacy] : undefined
    if (mapped) {
      storageSet(BACKGROUND_KEY, mapped[0])
      storageSet(ACCENT_KEY, mapped[1])
    }
  }
  return {
    background: storageGet(BACKGROUND_KEY) ?? DEFAULT_BACKGROUND,
    accent: (storageGet(ACCENT_KEY) as AccentOption['id'] | null) ?? DEFAULT_ACCENT,
  }
}

/** The resolved `--app-bg` as a colour a `theme-color` meta accepts; the raw property can be a `color-mix()` string. */
function resolveAppBackground(): string | null {
  const color = getComputedStyle(document.body).backgroundColor
  if (/^(#|rgb)/.test(color)) return color
  try {
    const ctx = document.createElement('canvas').getContext('2d')
    if (!ctx) return null
    ctx.fillStyle = '#010203'
    ctx.fillStyle = color
    if (ctx.fillStyle === '#010203') return null
    ctx.fillRect(0, 0, 1, 1)
    const [r, g, b] = ctx.getImageData(0, 0, 1, 1).data
    return `rgb(${r}, ${g}, ${b})`
  } catch {
    return null
  }
}

function backgroundFor(id: string): BackgroundOption {
  return BACKGROUNDS.find((b) => b.id === id) ?? BACKGROUNDS[0]
}

function accentFor(id: string): AccentOption {
  return ACCENTS.find((a) => a.id === id) ?? ACCENTS.find((a) => a.id === DEFAULT_ACCENT) ?? ACCENTS[0]
}

interface ThemeContextValue {
  background: string
  setBackground: (id: string) => void
  /** Shows a background without keeping it: the one before is back after a reload. */
  previewBackground: (id: string) => void
  accent: AccentOption['id']
  setAccent: (id: AccentOption['id']) => void
  backgrounds: BackgroundOption[]
  accents: AccentOption[]
}

const ThemeContext = createContext<ThemeContextValue | null>(null)

const DARK_QUERY = '(prefers-color-scheme: dark)'

let themeTransitionToken = 0
let activeThemeTransition: ViewTransition | null = null

/** Cross-fades ground, accent and scheme changes when View Transitions are available and motion is on. */
function runThemeTransition(apply: () => void) {
  syncMotionPace()
  if (reduceMotion() || typeof document.startViewTransition !== 'function') {
    apply()
    return
  }
  try {
    activeThemeTransition?.skipTransition()
  } catch {
    // Previous transition already settled.
  }
  const token = ++themeTransitionToken
  const root = document.documentElement
  root.dataset.themeTransition = ''
  let transition: ViewTransition
  try {
    transition = document.startViewTransition(() => {
      flushSync(apply)
    })
  } catch {
    if (token === themeTransitionToken) delete root.dataset.themeTransition
    apply()
    return
  }
  activeThemeTransition = transition
  const cleanup = () => {
    if (activeThemeTransition === transition) activeThemeTransition = null
    if (token === themeTransitionToken) delete root.dataset.themeTransition
  }
  transition.finished.then(cleanup, cleanup)
}

/** The OS light/dark setting, kept current so a `system` background flips along with it. */
function useSystemScheme(animateChanges: boolean): 'dark' | 'light' {
  const animateRef = useRef(animateChanges)
  animateRef.current = animateChanges
  const [scheme, setScheme] = useState<'dark' | 'light'>(() =>
    window.matchMedia(DARK_QUERY).matches ? 'dark' : 'light',
  )
  useEffect(() => {
    const query = window.matchMedia(DARK_QUERY)
    const onChange = (e: MediaQueryListEvent) => {
      const next = e.matches ? 'dark' : 'light'
      if (animateRef.current) runThemeTransition(() => setScheme(next))
      else setScheme(next)
    }
    query.addEventListener('change', onChange)
    return () => query.removeEventListener('change', onChange)
  }, [])
  return scheme
}

export function useThemeChoice(): ThemeContextValue {
  const ctx = useContext(ThemeContext)
  if (!ctx) throw new Error('useThemeChoice must be used within AppThemeProvider')
  return ctx
}

const NOOP_COLOR_SCHEME_MANAGER: MantineColorSchemeManager = {
  get: (defaultValue) => defaultValue,
  set: () => {},
  subscribe: () => {},
  unsubscribe: () => {},
  clear: () => {},
}

const themeCache = new Map<string, ReturnType<typeof createAppTheme>>()

function getCachedAppTheme(
  accentId: AccentOption['id'],
  ground: keyof typeof grounds,
  scheme: 'dark' | 'light',
  labels: ThemeLabels,
  respectReducedMotion?: boolean,
) {
  const key = `${accentId}|${ground}|${scheme}|${respectReducedMotion ? 1 : 0}|${labels.close}|${labels.firstPage}|${labels.previousPage}|${labels.nextPage}|${labels.lastPage}|${labels.showPassword}`
  let cached = themeCache.get(key)
  if (!cached) {
    const base = createAppTheme(accents[accentId], scheme, groundRamp(ground, accents[accentId]), labels)
    cached = respectReducedMotion ? { ...base, respectReducedMotion: true } : base
    themeCache.set(key, cached)
  }
  return cached
}

/** Wraps MantineProvider, swapping the accent palette, surface ramp and colour scheme to match. */
export function AppThemeProvider({
  children,
  skipStylesWhenKey,
  respectReducedMotion,
}: {
  children: React.ReactNode
  skipStylesWhenKey?: string
  respectReducedMotion?: boolean
}) {
  const [stored] = useState(readStored)
  const [backgroundId, setBackgroundState] = useState(stored.background)
  const [accentId, setAccentState] = useState(stored.accent)
  const background = backgroundFor(backgroundId)
  const accent = accentFor(accentId)
  const systemScheme = useSystemScheme(background.scheme === 'system')
  const scheme = background.scheme === 'system' ? systemScheme : background.scheme

  // Track the latest requested choice synchronously so rapid A -> B -> A switches (e.g. arrow keys
  // in the picker) never early-return against a stale committed value or let B overwrite A.
  const targetBackgroundRef = useRef(background.id)
  const targetAccentRef = useRef(accent.id)

  const previewBackground = useCallback((id: string) => {
    const next = backgroundFor(id).id
    if (next === targetBackgroundRef.current) return
    targetBackgroundRef.current = next
    runThemeTransition(() => setBackgroundState(targetBackgroundRef.current))
  }, [])
  const setBackground = useCallback(
    (id: string) => {
      storageSet(BACKGROUND_KEY, backgroundFor(id).id)
      previewBackground(id)
    },
    [previewBackground],
  )
  const setAccent = useCallback((id: AccentOption['id']) => {
    const next = accentFor(id).id
    storageSet(ACCENT_KEY, next)
    if (next === targetAccentRef.current) return
    targetAccentRef.current = next
    runThemeTransition(() => setAccentState(targetAccentRef.current))
  }, [])

  // The custom CSS in theme.css reads `[data-accent]`, `[data-ground]` and `[data-theme]` on the
  // root element. Sync in a layout effect so a View Transition captures the new theme attributes
  // synchronously inside flushSync, while keeping the `--app-bg` read deferred until after paint.
  useLayoutEffect(() => {
    const root = document.documentElement
    if (root.dataset.accent !== accent.id) root.dataset.accent = accent.id
    if (root.dataset.ground !== background.ground) root.dataset.ground = background.ground
    if (root.dataset.theme !== scheme) root.dataset.theme = scheme
  }, [accent.id, background.ground, scheme])

  useEffect(() => {
    const meta = document.querySelector('meta[name="theme-color"]')
    if (!meta) return
    return afterPaint(() => {
      const bg = resolveAppBackground()
      if (bg && meta.getAttribute('content') !== bg) meta.setAttribute('content', bg)
    })
  }, [accent.id, background.ground, scheme])

  // The Accessibility attributes (lib/a11yPrefs.ts). theme-init.js set them before first paint;
  // from here they follow the OS settings behind each "Match system" choice.
  useEffect(() => {
    applyA11yAttributes()
    return watchSystemA11y()
  }, [])

  const { _ } = useLingui()
  const labels = useMemo<ThemeLabels>(
    () => ({
      close: _(msg`Close`),
      firstPage: _(msg`First page`),
      previousPage: _(msg`Previous page`),
      nextPage: _(msg`Next page`),
      lastPage: _(msg`Last page`),
      showPassword: _(msg`Show password`),
    }),
    [_],
  )
  const mantineTheme = useMemo(
    () => getCachedAppTheme(accent.id, background.ground, scheme, labels, respectReducedMotion),
    [accent.id, background.ground, scheme, labels, respectReducedMotion],
  )
  const skipStyles = skipStylesWhenKey === `${accent.id}|${background.ground}|${scheme}`
  const value = useMemo(
    () => ({
      background: background.id,
      setBackground,
      previewBackground,
      accent: accent.id,
      setAccent,
      backgrounds: BACKGROUNDS,
      accents: ACCENTS,
    }),
    [background.id, accent.id, setBackground, previewBackground, setAccent],
  )

  return (
    <ThemeContext.Provider value={value}>
      <MantineProvider
        theme={mantineTheme}
        defaultColorScheme={scheme}
        forceColorScheme={scheme}
        colorSchemeManager={NOOP_COLOR_SCHEME_MANAGER}
        cssVariablesResolver={cssVariablesResolver}
        withCssVariables={!skipStyles}
        withGlobalClasses={!skipStyles}
      >
        {children}
      </MantineProvider>
    </ThemeContext.Provider>
  )
}
