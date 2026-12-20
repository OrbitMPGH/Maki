import { useState } from 'react'
import { reduceMotion } from './a11yPrefs'

export type MotionPref = 'pageTransitions' | 'coverMorph' | 'fastMotion'
const PREFS: Record<MotionPref, { key: string; on: boolean }> = {
  pageTransitions: { key: 'maki-page-transitions', on: true }, coverMorph: { key: 'maki-cover-morph', on: true }, fastMotion: { key: 'maki-fast-motion', on: false },
}
export const FAST_PACE = 0.55
export const motionPace = () => (document.documentElement.dataset.motion === 'fast' ? FAST_PACE : 1)

export function syncMotionPace() {
  const root = document.documentElement
  if (motionEnabled('fastMotion')) root.dataset.motion = 'fast'
  else delete root.dataset.motion
}
export const prefersReducedMotion = reduceMotion

export function motionEnabled(pref: MotionPref): boolean {
  const { key, on } = PREFS[pref]
  try { const stored = localStorage.getItem(key); return stored === null ? on : stored === 'on' } catch { return on }
}

export function useMotionPref(pref: MotionPref): [boolean, (on: boolean) => void] {
  const [on, setOn] = useState(() => motionEnabled(pref))
  const set = (next: boolean) => {
    setOn(next)
    const { key, on: byDefault } = PREFS[pref]
    try {
      if (next === byDefault) localStorage.removeItem(key)
      else localStorage.setItem(key, next ? 'on' : 'off')
    } catch {
    }
    if (pref === 'fastMotion') {
      if (next) document.documentElement.dataset.motion = 'fast'
      else delete document.documentElement.dataset.motion
    }
  }
  return [on, set]
}
