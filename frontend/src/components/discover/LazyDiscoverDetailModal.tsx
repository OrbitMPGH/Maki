import { lazy, Suspense, useEffect, useState, type ComponentProps } from 'react'
import type { DiscoverDetailModal } from './DiscoverDetailModal'
import { whenIdle } from '../../lib/routePreload'
import { loadDiscoverDetailModal, warmDiscoverDetailModal } from './discoverDetailModalChunk'

const Modal = lazy(() => loadDiscoverDetailModal().then((m) => ({ default: m.DiscoverDetailModal })))

/**
 * `DiscoverDetailModal` for pages in the startup bundle. Nothing loads until the first open (or the
 * idle warm), and once mounted the modal stays mounted so its close transition runs. The first
 * commit is always closed: a Mantine modal that mounts already open skips its enter transition.
 */
export function LazyDiscoverDetailModal(props: ComponentProps<typeof DiscoverDetailModal>) {
  const [wanted, setWanted] = useState(false)
  const [ready, setReady] = useState(false)
  if (props.item !== null && !wanted) setWanted(true)

  useEffect(() => whenIdle(warmDiscoverDetailModal), [])

  if (!wanted) return null
  return (
    <Suspense fallback={null}>
      <Modal {...props} item={ready ? props.item : null} />
      <Committed onCommit={setReady} />
    </Suspense>
  )
}

function Committed({ onCommit }: { onCommit: (committed: boolean) => void }) {
  useEffect(() => onCommit(true), [onCommit])
  return null
}
