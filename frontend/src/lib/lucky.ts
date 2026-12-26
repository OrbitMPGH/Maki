import { useCallback, useRef } from 'react'
import { missingCount } from '../api/hooks'
import { obtainedCount } from './chapterCounts'
import { CINEMATIC, EASE_CSS, pacedMs } from './motion'
import { reduceMotion } from './a11yPrefs'
import type { SeriesDto } from '../api/types'

/**
 * Still wants chapters, or has downloaded chapters left to read. A series nothing has reported
 * reading progress for counts as unread: Maki cannot tell it was finished, so it stays rollable.
 */
export function isUnfinished(s: SeriesDto): boolean {
  const have = obtainedCount(s)
  return missingCount(s) > 0 || (have > 0 && (s.readChapterCount ?? 0) < have)
}

/** Uniform pick. `exclude` is ignored when it would leave nothing to pick from. */
export function pickRandom<T>(pool: T[], exclude?: (t: T) => boolean): T | null {
  const narrowed = exclude ? pool.filter((x) => !exclude(x)) : pool
  const from = narrowed.length > 0 ? narrowed : pool
  if (from.length === 0) return null
  return from[Math.floor(Math.random() * from.length)]
}

export const prefersReducedMotion = reduceMotion

/** Spins whatever the returned ref is attached to. Resolves when the spin ends. */
export function useDiceTumble() {
  const scope = useRef<HTMLSpanElement>(null)
  const tumble = useCallback(async () => {
    const el = scope.current
    if (!el || prefersReducedMotion() || typeof el.animate !== 'function') return
    const anim = el.animate(
      [
        { transform: 'rotate(0deg) scale(1)' },
        { transform: 'rotate(360deg) scale(1.3)' },
        { transform: 'rotate(720deg) scale(1)' },
      ],
      { duration: pacedMs(CINEMATIC.dice), easing: EASE_CSS },
    )
    await anim.finished.catch(() => {})
  }, [])
  return { scope, tumble }
}
