import { Component, Suspense, useCallback, useEffect, useState, type ReactNode } from 'react'
import { t as now } from '@lingui/core/macro'
import { notifications } from '../lib/toast'

/** Renders nothing once a child throws (a chunk that failed to load), instead of unmounting the app. */
export class LazyBoundary extends Component<{ children: ReactNode; onError: () => void }, { failed: boolean }> {
  state = { failed: false }

  static getDerivedStateFromError() {
    return { failed: true }
  }

  componentDidCatch(error: unknown) {
    console.error('Lazy component failed to load', error)
    this.props.onError()
  }

  render() {
    return this.state.failed ? null : this.props.children
  }
}

/** Mantine gives the focus back from a 10 ms timer that unmounting cancels, and with motion off the exit ends at once. */
const FOCUS_RETURN_MS = 50

/**
 * Mounts an overlay on its first open and keeps it mounted, so its close transition runs. Also for
 * an overlay that is not lazy but should not sit mounted while closed. `children` gets `committed`,
 * false on the overlay's first commit: a Mantine modal or menu that mounts already open skips its
 * enter transition, so the caller holds it closed until then. Passing `onExited` to the overlay's
 * exit callback (`onExitTransitionEnd`) unmounts it again once it has closed.
 * If the overlay fails to load, a toast says so, `onFailed` runs (reset the lazy, close) and the next
 * open tries again.
 */
export function LazyOverlay({
  open,
  onFailed,
  children,
}: {
  open: boolean
  onFailed?: () => void
  children: (committed: boolean, onExited: () => void) => ReactNode
}) {
  const [wanted, setWanted] = useState(false)
  const [committed, setCommitted] = useState(false)
  const [failed, setFailed] = useState(false)
  const [exited, setExited] = useState(false)
  const handleExited = useCallback(() => {
    window.setTimeout(() => setExited(true), FOCUS_RETURN_MS)
  }, [])
  if (!open && failed) setFailed(false)
  if (open && exited) setExited(false)
  if (!open && exited && wanted) {
    setWanted(false)
    setCommitted(false)
  }
  if (open && !wanted && !failed) setWanted(true)
  if (!wanted) return null
  return (
    <LazyBoundary
      onError={() => {
        setFailed(true)
        setWanted(false)
        setCommitted(false)
        notifications.show({
          color: 'var(--danger)',
          message: now`This part of Maki didn't load. Check the connection and open it again.`,
        })
        onFailed?.()
      }}
    >
      <Suspense fallback={null}>
        {children(committed, handleExited)}
        <Committed onCommit={setCommitted} />
      </Suspense>
    </LazyBoundary>
  )
}

function Committed({ onCommit }: { onCommit: (committed: boolean) => void }) {
  // In a task of its own: Mantine's Portal mounts its children from a layout effect, and an update
  // made in this commit's effects lands in that same render, so the overlay would still mount open.
  useEffect(() => {
    const id = setTimeout(() => onCommit(true), 0)
    return () => clearTimeout(id)
  }, [onCommit])
  return null
}
