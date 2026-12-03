import { useEffect, type ComponentProps } from 'react'
import type { DiscoverDetailModal } from './DiscoverDetailModal'
import { whenIdle } from '../../lib/routePreload'
import { LazyOverlay } from '../LazyOverlay'
import { retryableLazy } from '../../lib/retryableLazy'
import { loadDiscoverDetailModal, warmDiscoverDetailModal } from './discoverDetailModalChunk'

const Modal = retryableLazy(() => loadDiscoverDetailModal().then((m) => ({ default: m.DiscoverDetailModal })))

/** `DiscoverDetailModal` for pages in the startup bundle: loaded on the first open or the idle warm. */
export function LazyDiscoverDetailModal(props: ComponentProps<typeof DiscoverDetailModal>) {
  useEffect(() => whenIdle(warmDiscoverDetailModal), [])
  return (
    <LazyOverlay
      open={props.item !== null}
      onFailed={() => {
        Modal.reset()
        props.onClose()
      }}
    >
      {(committed) => <Modal {...props} item={committed ? props.item : null} />}
    </LazyOverlay>
  )
}
