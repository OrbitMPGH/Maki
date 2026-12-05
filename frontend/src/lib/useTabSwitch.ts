import { useCallback, useEffect, useState, type AnimationEvent } from 'react'
import { reduceMotion } from './a11yPrefs'

/**
 * Becomes true once `value` changes from its initial value. Used with Mantine `<Tabs>` panels so
 * tab switches cross-fade in without playing an entrance animation on initial page arrival.
 */
export function useTabSwitched(value: string): boolean {
  const [state, setState] = useState({ initial: value, switched: false })
  if (!state.switched && state.initial !== value) {
    setState({ initial: state.initial, switched: true })
  }
  return state.switched
}

/**
 * Drives a one-shot CSS fade-in on a persistent tab panel wrapper when `value` changes while the
 * page is visible, clearing the attribute on animation end and when hidden by React `<Activity>`
 * so returning to a kept page never replays an old fade.
 */
export function useTabFade(value: string) {
  const [state, setState] = useState<{
    last: string
    phase: 'a' | 'b' | undefined
    visible: boolean
  }>({
    last: value,
    phase: undefined,
    visible: false,
  })

  // React `<Activity>` cleans up effects when hiding a kept page and re-runs them on reveal.
  useEffect(() => {
    setState((s) => (s.visible ? s : { ...s, visible: true }))
    return () => {
      setState((s) => (s.visible || s.phase !== undefined ? { ...s, visible: false, phase: undefined } : s))
    }
  }, [])

  if (state.last !== value) {
    const nextPhase = state.visible && !reduceMotion() ? (state.phase === 'a' ? 'b' : 'a') : undefined
    setState({ last: value, phase: nextPhase, visible: state.visible })
  }

  const onAnimationEnd = useCallback((e: AnimationEvent<HTMLElement>) => {
    if (e.target !== e.currentTarget) return
    setState((s) => (s.phase !== undefined ? { ...s, phase: undefined } : s))
  }, [])

  return {
    'data-tab-fade': state.phase,
    onAnimationEnd: state.phase ? onAnimationEnd : undefined,
  } as const
}
