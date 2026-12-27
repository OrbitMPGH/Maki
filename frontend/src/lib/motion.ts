import { motionPace } from './motionPrefs'

/**
 * The house motion for script: Web Animations calls and Mantine's overlays (theme.ts).
 * Mirrors `--ease`, `--ease-move`, `--ease-loop`, `--dur-*`, `--move-*` and `--scale-open` at the top of
 * theme.css, and the two must stay in step. The movements made of them are the `mv-*` classes there.
 */

/** `--ease` as bezier points: the distance of something that arrives from nothing. */
export const EASE = [0.16, 1, 0.3, 1] as const
/** `--ease` as a CSS timing function, for element.animate() and Mantine's transitions. */
export const EASE_CSS = 'cubic-bezier(0.16, 1, 0.3, 1)'

/** `--ease-move`: every fade, and anything that travels or grows between two places you can see. */
export const EASE_MOVE = [0.3, 0.2, 0.1, 1] as const
/** `--ease-move` as a CSS timing function. */
export const EASE_MOVE_CSS = 'cubic-bezier(0.3, 0.2, 0.1, 1)'
/** Something that arrives: its fade on one curve, its distance on the other. For `opacity, transform`, in that order. */
export const EASE_ARRIVE_CSS = `${EASE_MOVE_CSS}, ${EASE_CSS}`

/** `--ease-loop`, the symmetric curve for anything that repeats (pulses, sweeps). Spinners stay linear. */
export const EASE_LOOP = [0.45, 0, 0.55, 1] as const
/** `--ease-loop` as a CSS timing function, also for a blend that must not snap (the cover tint). */
export const EASE_LOOP_CSS = 'cubic-bezier(0.45, 0, 0.55, 1)'

/** `--dur-*`, in seconds. */
export const DUR = { fast: 0.12, base: 0.15, medium: 0.18, slide: 0.25, flight: 0.32, slow: 0.35, highlight: 1.8 } as const

/** `--move-rise` and `--move-step` in pixels, and `--scale-open`: how far something new comes from. */
export const MOVE = { rise: 6, step: 24, open: 0.97 } as const

/** `MOVE.step` toward the side a next page comes from, as `translateX` takes it. `back` for the other side. */
export const stepX = (back = false) => (document.documentElement.dir === 'rtl' ? -1 : 1) * (back ? -MOVE.step : MOVE.step)

/** `transitionProps` for an overlay that is the page rather than something over it: it appears at once. */
export const NO_TRANSITION = { duration: 0 } as const

/**
 * Page changes (lib/pageTransition.ts): the new page's rise, and a cover flying into the poster. The
 * rise runs alongside the view-transition cross-fade (`--dur-medium` in theme.css), so it matches it.
 */
export const PAGE = { rise: DUR.medium, coverFlight: DUR.flight } as const

/**
 * Rewind and the Discover hero stage a slide or a backdrop rather than answer a click, so they run
 * longer than the UI scale, and so does a roll of the dice. They still take the house curve.
 */
export const CINEMATIC = { enter: 0.4, fade: 0.55, backdrop: 0.9, countUp: 1.6, dice: 0.5 } as const

/** How long a Rewind slide and a Discover hero pick stay up, in seconds. Reading time, so never paced. */
export const DWELL = { rewindSlide: 6, heroPick: 8 } as const

/** A duration in seconds at the current pace: shorter under "Faster animations". */
export const paced = (seconds: number) => seconds * motionPace()

/** The same in milliseconds, as element.animate() and Mantine take them. */
export const pacedMs = (seconds: number) => Math.round(seconds * 1000 * motionPace())
