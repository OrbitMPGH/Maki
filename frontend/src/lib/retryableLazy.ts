import { createElement, lazy, type FunctionComponent, type ReactNode } from 'react'
import { realLoad, skipSpeculativeFetch, warmChunk } from './routePreload'

/**
 * `lazy` that a failed import does not break for good: React keeps a lazy component's rejection,
 * so `reset` swaps in a fresh one and the next render imports again. Once the chunk is in it renders
 * without suspending, and `preload` fetches it ahead of use, so a tab switched to does not blank.
 */
export function retryableLazy<C extends (props: never) => ReactNode>(load: () => Promise<{ default: C }>) {
  type P = C extends (props: infer Q) => ReactNode ? (unknown extends Q ? object : Q & object) : never
  const typed = load as unknown as () => Promise<{ default: FunctionComponent<P> }>
  let resolved: FunctionComponent<P> | null = null
  const remembered = () =>
    typed().then((mod) => {
      resolved = mod.default
      return mod
    })
  const fresh = () => lazy(realLoad(remembered)) as unknown as FunctionComponent<P>
  let current = fresh()
  function Retryable(props: P) {
    return createElement(resolved ?? current, props)
  }
  Retryable.reset = () => {
    current = fresh()
  }
  Retryable.preload = () => {
    if (!resolved && !skipSpeculativeFetch()) void warmChunk(remembered)
  }
  return Retryable
}
