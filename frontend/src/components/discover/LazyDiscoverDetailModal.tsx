import { lazy, useEffect, type ComponentProps } from 'react'
import type { DiscoverDetailModal } from './DiscoverDetailModal'
import { realLoad, whenIdle } from '../../lib/routePreload'
import { LazyOverlay } from '../LazyOverlay'
import { loadDiscoverDetailModal, warmDiscoverDetailModal } from './discoverDetailModalChunk'

const Modal = lazy(realLoad(() => loadDiscoverDetailModal().then((m) => ({ default: m.DiscoverDetailModal }))))

/** `DiscoverDetailModal` for pages in the startup bundle: loaded on the first open or the idle warm. */
export function LazyDiscoverDetailModal(props: ComponentProps<typeof DiscoverDetailModal>) {
  useEffect(() => whenIdle(warmDiscoverDetailModal), [])
  return (
    <LazyOverlay open={props.item !== null}>
      {(committed) => <Modal {...props} item={committed ? props.item : null} />}
    </LazyOverlay>
  )
}
