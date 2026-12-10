import { Component, Suspense, useEffect, useState, type ReactNode } from 'react'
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

/**
 * Mounts a lazily loaded overlay on its first open and keeps it mounted, so its close transition
 * runs. `children` gets `committed`, false on the overlay's first commit: a Mantine modal that
 * mounts already open skips its enter transition, so the caller holds it closed until then.
 * If the overlay fails to load, a toast says so, `onFailed` runs (reset the lazy, close) and the next
 * open tries again.
 */
export function LazyOverlay({
  open,
  onFailed,
  children,
}: {
  open: boolean
  onFailed: () => void
  children: (committed: boolean) => ReactNode
}) {
  const [wanted, setWanted] = useState(false)
  const [committed, setCommitted] = useState(false)
  const [failed, setFailed] = useState(false)
  if (!open && failed) setFailed(false)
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
        onFailed()
      }}
    >
      <Suspense fallback={null}>
        {children(committed)}
        <Committed onCommit={setCommitted} />
      </Suspense>
    </LazyBoundary>
  )
}

function Committed({ onCommit }: { onCommit: (committed: boolean) => void }) {
  useEffect(() => onCommit(true), [onCommit])
  return null
}
