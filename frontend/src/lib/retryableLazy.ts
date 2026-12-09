import { createElement, lazy, type FunctionComponent, type ReactNode } from 'react'
import { realLoad } from './routePreload'

/**
 * `lazy` that a failed import does not break for good: React keeps a lazy component's rejection,
 * so `reset` swaps in a fresh one and the next render imports again.
 */
export function retryableLazy<C extends (props: never) => ReactNode>(load: () => Promise<{ default: C }>) {
  type P = C extends (props: infer Q) => ReactNode ? (unknown extends Q ? object : Q & object) : never
  const typed = load as unknown as () => Promise<{ default: FunctionComponent<P> }>
  const fresh = () => lazy(realLoad(typed)) as unknown as FunctionComponent<P>
  let current = fresh()
  function Retryable(props: P) {
    return createElement(current, props)
  }
  Retryable.reset = () => {
    current = fresh()
  }
  return Retryable
}
