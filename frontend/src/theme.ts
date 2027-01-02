import { Anchor, Badge, Button, Card, type CollapseProps, type ComboboxProps, type CSSVariablesResolver, type DrawerProps, type MantineColorScheme, type MantineColorsTuple, type MantineThemeOverride, type MantineTransition, type ModalProps, Notification, Pagination, Paper, PasswordInput, type PopoverProps, Rating, type SegmentedControlProps, type SpoilerProps, Table, type VariantColorsResolver, createTheme, defaultVariantColorsResolver } from '@mantine/core'
import type { KeyboardEvent, ReactNode } from 'react'
import { DUR, EASE_ARRIVE_CSS, EASE_CSS, EASE_MOVE_CSS, MOVE, pacedMs } from './lib/motion'
import { reduceMotion } from './lib/a11yPrefs'
import { MODAL_SIZE } from './components/ui/modalSizes'

const ModalPassthrough = ({ children }: { children?: ReactNode }) => children

/**
 * Maki design system.
 *
 * Content-first, cinematic dark UI for a self-hosted collection manager. The
 * dark scale is overridden to a cohesive near-black elevation ramp so every
 * Mantine surface picks up the look for free; `brand` (blush by default) is
 * the single accent. Semantic status hues live in ./components/ui/status.tsx.
 */

const brand: MantineColorsTuple = [
  '#eef1ff',
  '#dde2ff',
  '#b8c1ff',
  '#8f9cff',
  '#6d7dff',
  '#5566f5',
  '#4553e6',
  '#3742c4',
  '#2d38a0',
  '#232c80',
]

const blush: MantineColorsTuple = [
  '#fff0f4',
  '#ffe0e9',
  '#f9c3d3',
  '#f2a2bb',
  '#ee7fa4',
  '#e86d96',
  '#c4476e',
  '#b8436a',
  '#953556',
  '#752a45',
]

const rose: MantineColorsTuple = [
  '#ffe9f0',
  '#ffd0de',
  '#ff9fbd',
  '#ff6a99',
  '#ff3d7c',
  '#f52069',
  '#e11060',
  '#be0a52',
  '#970c45',
  '#7a0f3b',
]

const emerald: MantineColorsTuple = [
  '#e6fcf1',
  '#c9f7e0',
  '#96efc4',
  '#5fe6a6',
  '#33dd8d',
  '#1bc97a',
  '#0fb46c',
  '#08935a',
  '#0a7449',
  '#0a5d3c',
]

const amber: MantineColorsTuple = [
  '#fff8e1',
  '#ffecb3',
  '#ffdf85',
  '#ffd257',
  '#ffc531',
  '#f0ad14',
  '#d1930a',
  '#a5730a',
  '#7f590c',
  '#674709',
]

const vermilion: MantineColorsTuple = [
  '#fff0eb',
  '#ffdcd2',
  '#ffb8a5',
  '#ff9174',
  '#fb6e4c',
  '#ef5634',
  '#d43d1f',
  '#b03018',
  '#8c2714',
  '#6e2011',
]

const teal: MantineColorsTuple = [
  '#e3fbf8',
  '#c3f2ec',
  '#8fe5da',
  '#57d4c6',
  '#2dc2b3',
  '#17ab9d',
  '#0e8f84',
  '#0b766d',
  '#0a5e58',
  '#094b47',
]

const plum: MantineColorsTuple = [
  '#fbeefb',
  '#f3d8f3',
  '#e6b0e6',
  '#d888d9',
  '#c965cc',
  '#b84cbc',
  '#9e3aa3',
  '#832e88',
  '#69256e',
  '#521d57',
]

/** Selectable accent palettes; the CSS-variable side lives in theme.css under [data-accent]. */
export const accents: Record<string, MantineColorsTuple> = {
  indigo: brand,
  blush,
  rose,
  emerald,
  amber,
  vermilion,
  teal,
  plum,
}

// Near-black elevation ramp. 7 = app body, 6 = cards, 5 = elevated (modals),
// 4 = borders, 2 = dimmed text, 0 = primary text. `night` is the base ramp (`tinted` is the
// default ground, see theme-context.tsx); the others are selectable grounds whose CSS side lives in theme.css under [data-ground].
const dark: MantineColorsTuple = [
  '#c7cad4',
  '#a9adba',
  '#8b90a0',
  '#5d6373',
  '#2b303b',
  '#1f232d',
  '#161922',
  '#0f121a',
  '#0a0c12',
  '#06070b',
]

const charcoal: MantineColorsTuple = [
  '#c6c4bf',
  '#a8a6a1',
  '#8a8884',
  '#5a5956',
  '#2a2a2a',
  '#1e1e1e',
  '#181818',
  '#0f0f0f',
  '#0a0a0a',
  '#060606',
]

// Faint green: the refresh's surfaces under the default neutral ink.
const moss: MantineColorsTuple = [
  '#c7cad4',
  '#a9adba',
  '#8b90a0',
  '#5d6373',
  '#2e332e',
  '#222622',
  '#1b1e1b',
  '#0e100e',
  '#0a0c0a',
  '#060706',
]

// Neutral ramp under the tinted ground, wider from body to card than charcoal's: the mix toward
// the accent lifts the body more than the cards in relative terms, so an equal ramp reads flat.
const tintedBase: MantineColorsTuple = [
  '#c7cad4',
  '#a9adba',
  '#8b90a0',
  '#5d6373',
  '#303030',
  '#222222',
  '#1b1b1b',
  '#0b0b0b',
  '#070707',
  '#040404',
]

// OLED black: the body and cards are both true black, so only the elevated step lifts at all.
const ink: MantineColorsTuple = [
  '#c7cad4',
  '#a9adba',
  '#8b90a0',
  '#5d6373',
  '#2a2a2a',
  '#0b0b0b',
  '#000000',
  '#000000',
  '#000000',
  '#000000',
]

/** Selectable surface ramps; the CSS-variable side lives in theme.css under [data-ground]. */
export const grounds: Record<string, MantineColorsTuple> = {
  night: dark,
  charcoal,
  moss,
  tinted: tintedBase,
  cover: tintedBase,
  ink,
}

function mixHex(a: string, b: string, t: number): string {
  const parse = (h: string) => [1, 3, 5].map((i) => parseInt(h.slice(i, i + 2), 16))
  const [ar, ag, ab] = parse(a)
  const [br, bg, bb] = parse(b)
  const channel = (x: number, y: number) => Math.round(x + (y - x) * t).toString(16).padStart(2, '0')
  return `#${channel(ar, br)}${channel(ag, bg)}${channel(ab, bb)}`
}

/** The accent's primary shade in the dark scheme, the hex `--brand` carries in theme.css. */
export function accentSwatch(key: keyof typeof accents): string {
  const tuple = accents[key]
  return tuple[Math.min(primaryShades.get(tuple)?.dark ?? 5, 5)]
}

/**
 * The surface ramp for a ground. Tinted mixes every surface 4% toward the accent, the same rule
 * theme.css applies with color-mix, so the black belongs to whichever accent is active.
 */
export function groundRamp(ground: keyof typeof grounds, accent: MantineColorsTuple): MantineColorsTuple {
  const base = grounds[ground] ?? dark
  const hex = accent[Math.min(primaryShades.get(accent)?.dark ?? 5, 5)]
  // OLED black's borders carry the accent, as theme.css does. Cover tint mixes toward the cover in
  // CSS and remaps Mantine's scale onto those tokens there, so this is only its first paint.
  if (ground === 'ink') return base.map((c, i) => (i === 4 ? mixHex(c, hex, 0.12) : c)) as unknown as MantineColorsTuple
  if (ground !== 'tinted' && ground !== 'cover') return base
  return base.map((c, i) => (i >= 4 ? mixHex(c, hex, 0.04) : c)) as unknown as MantineColorsTuple
}

// Rose's shade 5 only reaches 4:1 under white text; one shade down clears 4.5:1.
// Blush fills at shade 4 in dark with dark text; light takes shade 6 with white.
// Vermilion and plum fill one shade down for white text; teal fills at 5 with dark text in dark and
// needs shade 7 for white text in light.
const primaryShades = new Map<MantineColorsTuple, { light: number; dark: number }>([
  [rose, { light: 6, dark: 6 }],
  [blush, { light: 6, dark: 4 }],
  [vermilion, { light: 6, dark: 6 }],
  [teal, { light: 7, dark: 5 }],
  [plum, { light: 6, dark: 6 }],
])

/**
 * Text on a brand fill comes from `--brand-on` (theme.css), which theme.css already sets per accent
 * and per scheme. Mantine's own resolver judges lightness from the light-scheme shade whatever
 * scheme is active, so blush's pale dark fill would otherwise get white labels.
 */
const variantColorResolver: VariantColorsResolver = (input) => {
  const resolved = defaultVariantColorsResolver(input)
  const isBrand =
    !input.color || input.color === 'brand' || input.color === 'var(--brand)' || input.color === input.theme.primaryColor
  if (input.variant === 'filled' && isBrand) return { ...resolved, color: 'var(--brand-on)' }
  // The light variant writes in the fill shade, which Emerald and Amber keep too pale for text in Light.
  if (input.variant === 'light' && isBrand) return { ...resolved, color: 'var(--brand-fg)' }
  // Danger text on its own 10% tint falls just under 4.5:1 in dark.
  if (input.variant === 'light' && input.color === 'var(--danger)') return { ...resolved, color: 'var(--danger-fg)' }
  return resolved
}

/**
 * Light-variant badges and buttons write in shade 9 in Light, which misses 4.5:1 on its own tint for
 * the warmer hues (yellow 2.3:1 on Paper). Each is darkened just enough to clear 4.6:1 on Paper.
 */
const lightVariantText = Object.fromEntries(
  Object.entries({ red: 85, blue: 95, cyan: 90, teal: 85, green: 80, lime: 70, yellow: 65, orange: 75 }).map(
    ([hue, share]) => [`--mantine-color-${hue}-light-color`, `color-mix(in srgb, var(--mantine-color-${hue}-9) ${share}%, black)`],
  ),
)

/**
 * Anchors take `--brand-fg`. Mantine colours them with the primary shade, a fill colour that
 * emerald and amber cannot carry as text in Light. Set here because Mantine injects its own value
 * after theme.css.
 */
export const cssVariablesResolver: CSSVariablesResolver = () => ({
  variables: {},
  light: {
    '--mantine-color-anchor': 'var(--brand-fg)',
    '--mantine-color-text': 'var(--ink)',
    // Mantine's light fill is a fixed pale tint of the accent, cold on Paper. Mixed into the card colour
    // rather than transparent, so --brand-fg keeps 4.5:1 on a button that sits straight on the page.
    '--mantine-color-brand-light': 'color-mix(in srgb, var(--brand) 15%, var(--surface))',
    '--mantine-color-brand-light-hover': 'color-mix(in srgb, var(--brand) 18%, var(--surface))',
    ...lightVariantText,
  },
  dark: { '--mantine-color-anchor': 'var(--brand-fg)', '--mantine-color-text': 'var(--ink)' },
})

/**
 * Builds the Mantine theme for a given accent palette (defaults to indigo) and the active scheme.
 * The primary shade is pinned to a single number for that scheme: Mantine reads the light shade
 * when it picks contrast colours for checkboxes, radios and pagination, so a per-scheme object
 * would judge the dark fill by the light one.
 */
export function createAppTheme(
  accent: MantineColorsTuple = brand,
  scheme: MantineColorScheme = 'dark',
  ground: MantineColorsTuple = dark,
  /** Mantine's icon-only controls have no text of their own, so the caller passes translated labels. */
  labels?: ThemeLabels,
) {
  const shades = primaryShades.get(accent) ?? (themeBase.primaryShade as { light: number; dark: number })
  const primaryShade = (scheme === 'light' ? shades.light : shades.dark) as 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8 | 9
  const closeButtonProps = labels ? { 'aria-label': labels.close } : undefined
  const paginationLabels = labels && {
    first: labels.firstPage,
    previous: labels.previousPage,
    next: labels.nextPage,
    last: labels.lastPage,
  }
  return createTheme({
    ...themeBase,
    primaryShade,
    variantColorResolver,
    colors: { brand: accent, dark: ground },
    components: {
      ...themeBase.components,
      Modal: { defaultProps: (): Partial<ModalProps> => ({ ...modalDefaults(), closeButtonProps }) },
      Drawer: {
        classNames: {
          header: 'utility-modal-header',
          title: 'utility-modal-title',
          close: 'utility-modal-close',
        },
        defaultProps: (): Partial<DrawerProps> => ({
          closeButtonProps,
          attributes: dialogHeaderAttributes,
          // Mantine's slides list transform before opacity, and the backdrop beside them only fades.
          transitionProps: reduceMotion()
            ? { ...overlayTransition(DUR.medium, 'fade'), timingFunction: EASE_MOVE_CSS }
            : { ...overlayTransition(DUR.medium), timingFunction: `${EASE_CSS}, ${EASE_MOVE_CSS}` },
          overlayProps: { transitionProps: { timingFunction: EASE_MOVE_CSS } },
        }),
      },
      Notification: Notification.extend({ defaultProps: { closeButtonProps } }),
      Pagination: Pagination.extend({
        defaultProps: paginationLabels && {
          getControlProps: (control) => ({ 'aria-label': paginationLabels[control] }),
        },
      }),
      // Mantine's toggle is English and out of the tab order. Once it is reachable, Space toggles it
      // (Mantine's own key handler) and Enter is passed on as the mousedown Mantine toggles on.
      PasswordInput: PasswordInput.extend({
        defaultProps: labels && {
          visibilityToggleButtonProps: {
            'aria-label': labels.showPassword,
            tabIndex: 0,
            onKeyDown: (event: KeyboardEvent<HTMLButtonElement>) => {
              if (event.key !== 'Enter') return
              event.preventDefault()
              event.currentTarget.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }))
            },
          },
        },
      }),
    },
  })
}

export interface ThemeLabels {
  close: string
  firstPage: string
  previousPage: string
  nextPage: string
  lastPage: string
  showPassword: string
}

// Mantine renders dialog headers as <header>, a second banner landmark next to the app shell's.
const dialogHeaderAttributes = { header: { role: 'presentation' } }

/**
 * Overlays move on the house curves (the fade on one, the distance on the other) and the token scale
 * (lib/motion.ts) instead of Mantine's stock `ease`. These defaultProps are functions, which Mantine
 * calls on every render, so a flip of "Faster animations" reaches the next overlay to open without rebuilding the theme. A
 * `transitionProps` passed at the call site replaces the whole object, curve included. Combobox
 * dropdowns (Select, Autocomplete) default to Mantine's 0 ms, so they get the Popover's timing below.
 */
const overlayTransition = (seconds: number, transition?: MantineTransition) => ({
  ...(transition && { transition }),
  duration: pacedMs(seconds),
  timingFunction: EASE_ARRIVE_CSS,
})

const popoverScaleFade: MantineTransition = {
  in: { opacity: 1, transform: 'scale(1)' },
  out: { opacity: 0, transform: `scale(${MOVE.open})` },
  transitionProperty: 'opacity, transform',
}

const popoverTransition = () => overlayTransition(DUR.base, reduceMotion() ? 'fade' : popoverScaleFade)

const sheetSlide: MantineTransition = {
  in: { opacity: 1, transform: 'translateY(0)' },
  out: { opacity: 0, transform: 'translateY(100%)' },
  transitionProperty: 'opacity, transform',
}

/** A window, a drawer or a menu on a phone: up from below on arrival's two curves, and down on the one for travel. */
export const sheetTransition = (opened: boolean) => ({
  ...overlayTransition(DUR.flight, reduceMotion() ? 'fade' : sheetSlide),
  ...(!opened && { timingFunction: EASE_MOVE_CSS }),
})

const modalDefaults = () => ({
  attributes: dialogHeaderAttributes,
  radius: 'lg',
  padding: 'lg',
  size: MODAL_SIZE.narrow,
  centered: true,
  scrollAreaComponent: ModalPassthrough,
  overlayProps: { backgroundOpacity: 0.6 },
  classNames: {
    content: 'utility-modal-content',
    header: 'utility-modal-header',
    title: 'utility-modal-title',
    close: 'utility-modal-close',
    body: 'utility-modal-body',
  },
  // Mantine's own default names the transition, and this object replaces it rather than merging.
  transitionProps: overlayTransition(DUR.medium, reduceMotion() ? 'fade' : 'fade-down'),
})

const themeBase: MantineThemeOverride = {
  primaryColor: 'brand',
  primaryShade: { light: 6, dark: 5 },
  // Emerald and amber fills are too light for white labels; this flips them to black.
  autoContrast: true,
  colors: { brand, dark },
  defaultRadius: 'md',
  fontFamily:
    '"Onest Variable", Onest, ui-sans-serif, -apple-system, "Segoe UI", Roboto, Helvetica, Arial, "Hiragino Sans", "Yu Gothic UI", "Meiryo UI", "Noto Sans JP", "Apple SD Gothic Neo", "Malgun Gothic", "Noto Sans KR", sans-serif',
  fontFamilyMonospace:
    'ui-monospace, "JetBrains Mono", "SFMono-Regular", "Cascadia Code", Menlo, monospace',
  // One step per role: xs is meta, sm is body, matching --type-meta and --type-body in theme.css.
  fontSizes: {
    xs: '0.8125rem',
    sm: '0.9375rem',
    md: '1rem',
    lg: '1.125rem',
    xl: '1.25rem',
  },
  headings: {
    fontFamily:
      '"Bricolage Grotesque Variable", "Onest Variable", ui-sans-serif, -apple-system, "Segoe UI", Roboto, "Hiragino Sans", "Yu Gothic UI", "Meiryo UI", "Noto Sans JP", "Apple SD Gothic Neo", "Malgun Gothic", "Noto Sans KR", sans-serif',
    fontWeight: '700',
    sizes: {
      h1: { fontSize: '1.9rem', lineHeight: '1.2', fontWeight: '800' },
      h2: { fontSize: '1.5rem', lineHeight: '1.25', fontWeight: '800' },
      h3: { fontSize: '1.2rem', lineHeight: '1.3' },
      h4: { fontSize: '1rem', lineHeight: '1.4' },
    },
  },
  radius: {
    xs: '4px',
    sm: '6px',
    md: '9px',
    lg: '13px',
    xl: '20px',
  },
  shadows: {
    sm: '0 1px 2px rgba(0,0,0,.4)',
    md: '0 4px 16px -4px rgba(0,0,0,.5)',
    lg: '0 12px 40px -8px rgba(0,0,0,.6)',
  },
  cursorType: 'pointer',
  respectReducedMotion: true,
  components: {
    Card: Card.extend({
      defaultProps: { radius: 'lg', withBorder: true },
    }),
    Paper: Paper.extend({
      defaultProps: { radius: 'lg' },
    }),
    Button: Button.extend({
      defaultProps: { radius: 'md' },
    }),
    // A link in running text must not rely on colour alone (WCAG 1.4.1). Links that read as rows,
    // titles or breadcrumbs pass underline="hover" at the call site.
    Anchor: Anchor.extend({
      defaultProps: { underline: 'always' },
    }),
    Badge: Badge.extend({
      defaultProps: { radius: 'sm', fw: 600 },
    }),
    Rating: Rating.extend({
      defaultProps: { color: 'var(--rating)' },
    }),
    /**
     * The utility tier: every ordinary dialog gets the raised card, the sectioned header over a
     * hairline and a body that scrolls under it, without touching the call site. The immersive
     * Discover modal opts out by passing `padding={0} title={null} withCloseButton={false}` (no
     * header renders at all) and its own content styles.
     *
     * No scroll wrapper around header and body: Mantine's default wraps both, so the scrollbar ran
     * past the title and the content box could overflow on top of it. The content is a flex column
     * instead and only `.utility-modal-body` scrolls (theme.css).
     */
    Modal: { defaultProps: (): Partial<ModalProps> => modalDefaults() },
    // Menu and HoverCard render a Popover and inherit this.
    Popover: { defaultProps: (): Partial<PopoverProps> => ({ transitionProps: popoverTransition() }) },
    Combobox: { defaultProps: (): Partial<ComboboxProps> => ({ transitionProps: popoverTransition() }) },
    // Off Mantine's stock 200ms `ease` too. Disclosures and the segmented indicator are opened often
    // enough that slow reads as lag. Mantine only skips the height animation for the OS setting; with
    // Reduce motion chosen in the app alone it would wait for a transitionend the global
    // reduced-motion rule never lets fire, and the panel would stay stuck at a fixed height.
    Collapse: {
      defaultProps: (): Partial<CollapseProps> => ({
        transitionDuration: reduceMotion() ? 0 : pacedMs(DUR.medium),
        transitionTimingFunction: EASE_MOVE_CSS,
      }),
    },
    SegmentedControl: {
      defaultProps: (): Partial<SegmentedControlProps> => ({
        transitionDuration: reduceMotion() ? 0 : pacedMs(DUR.medium),
        transitionTimingFunction: EASE_MOVE_CSS,
      }),
    },
    Spoiler: {
      defaultProps: (): Partial<SpoilerProps> => ({
        transitionDuration: reduceMotion() ? 0 : pacedMs(DUR.slide),
      }),
    },
    Table: Table.extend({
      defaultProps: { verticalSpacing: 'sm', horizontalSpacing: 'md' },
    }),
  },
}
