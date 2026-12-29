import { useEffect, type ComponentProps } from 'react'
import type { DiscoverDetailModal } from './DiscoverDetailModal'
import { LazyOverlay } from '../LazyOverlay'
import { retryableLazy } from '../../lib/retryableLazy'
import { loadDiscoverDetailModal } from './discoverDetailModalChunk'

const Modal = retryableLazy(() => loadDiscoverDetailModal().then((m) => ({ default: m.DiscoverDetailModal })))

/** Loads it once the pointer or focus is on something with a cover, so the pressed one can leave at once. */
function warmOnIntent() {
  const onIntent = (event: Event) => {
    const at = event.target instanceof Element ? event.target.closest('a, button, [role="button"]') : null
    if (!at || !(at.querySelector('img') ?? at.closest('.cover-card'))) return
    stop()
    Modal.preload()
  }
  const types = ['pointerover', 'focusin', 'pointerdown'] as const
  const options = { capture: true, passive: true }
  for (const type of types) document.addEventListener(type, onIntent, options)
  const stop = () => {
    for (const type of types) document.removeEventListener(type, onIntent, options)
  }
  return stop
}

/** `DiscoverDetailModal` for pages in the startup bundle: loaded shortly before the first open. */
export function LazyDiscoverDetailModal(props: ComponentProps<typeof DiscoverDetailModal>) {
  useEffect(warmOnIntent, [])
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
