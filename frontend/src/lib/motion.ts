import { motionPace } from './motionPrefs'

export const EASE = [0.16, 1, 0.3, 1] as const
export const EASE_CSS = 'cubic-bezier(0.16, 1, 0.3, 1)'
export const EASE_LOOP = [0.45, 0, 0.55, 1] as const
export const EASE_LOOP_CSS = 'cubic-bezier(0.45, 0, 0.55, 1)'
export const DUR = { fast: 0.12, base: 0.15, medium: 0.18, slide: 0.25, slow: 0.35 } as const
export const NO_TRANSITION = { duration: 0 } as const

/**
 * Page changes (lib/pageTransition.ts): the new page's rise, and a cover flying into the poster. The
 * rise runs alongside the view-transition cross-fade (`--dur-medium` in theme.css), so it matches it.
 */
export const PAGE = { rise: DUR.medium, coverFlight: 0.44 } as const
export const CINEMATIC = { enter: 0.4, fade: 0.55, backdrop: 0.9, countUp: 1.6 } as const
export const DWELL = { rewindSlide: 6, heroPick: 8 } as const
export const paced = (seconds: number) => seconds * motionPace()
export const pacedMs = (seconds: number) => Math.round(seconds * 1000 * motionPace())
