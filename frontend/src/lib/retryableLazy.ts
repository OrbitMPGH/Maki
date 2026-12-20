import { createElement, lazy, type FunctionComponent, type ReactNode } from 'react'
import { realLoad, skipSpeculativeFetch, warmChunk } from './routePreload'

export function retryableLazy<C extends (props: never) => ReactNode>(load: () => Promise<{ default: C }>) {
  type P = C extends (props: infer Q) => ReactNode ? (unknown extends Q ? object : Q & object) : never
  const typed = load as unknown as () => Promise<{ default: FunctionComponent<P> }>
  let resolved: FunctionComponent<P> | null = null
  const remembered = () =>
    typed().then((mod) => { resolved = mod.default; return mod })
  const fresh = () => lazy(realLoad(remembered)) as unknown as FunctionComponent<P>
  let current = fresh()
  function Retryable(props: P) { return createElement(resolved ?? current, props) }
  Retryable.reset = () => { current = fresh() }
  Retryable.preload = () => { if (!resolved && !skipSpeculativeFetch()) void warmChunk(remembered) }
  return Retryable
}
