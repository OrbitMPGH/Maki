import { useState } from 'react'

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
 * Alternates `'a'` / `'b'` whenever `value` changes after mount, staying `undefined` on arrival.
 * Drives paired CSS fade-in keyframes on a persistent panel wrapper without remounting children
 * or disturbing internal state and focus.
 */
export function useTabFade(value: string): 'a' | 'b' | undefined {
  const [state, setState] = useState<{ last: string; phase: 'a' | 'b' | undefined }>({
    last: value,
    phase: undefined,
  })
  if (state.last !== value) {
    setState({ last: value, phase: state.phase === 'a' ? 'b' : 'a' })
  }
  return state.phase
}
