import { createElement, lazy, type FunctionComponent, type ReactNode } from 'react'
import { realLoad, skipSpeculativeFetch, warmChunk } from './routePreload'

/** The ones whose last import failed. */
const failed = new Set<() => void>()

/** Lets every part that didn't load try again on its next render. Call it once the failure is on show, never while rendering. */
export function forgetFailedLoads() {
  for (const reset of failed) reset()
  failed.clear()
}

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
    }, (error: unknown) => {
      failed.add(Retryable.reset)
      throw error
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
  /** For a change that waits for it: once this resolves, it renders without suspending. */
  Retryable.load = (): Promise<unknown> => (resolved ? Promise.resolve() : remembered())
  return Retryable
}
