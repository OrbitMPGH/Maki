import { Component, type ReactNode } from 'react'
import { useLocation } from 'react-router-dom'
import { useLingui } from '@lingui/react/macro'
import { IconArrowLeft, IconRefresh } from '../lib/icons'
import { EmptyState } from './ui/EmptyState'

export function RouteErrorBoundary({ children }: { children: ReactNode }) {
  const { pathname } = useLocation()
  return <Catcher pathname={pathname} fallback={<RouteErrorFallback />}> {children} </Catcher>
}

function RouteErrorFallback() {
  const { t } = useLingui()
  return (
    <EmptyState
      art="missing" headingOrder={1} title={t`This page hit an error`} description={t`Reloading usually clears it. If it keeps happening, check the browser console.`}
      actionLabel={t`Reload`} onAction={() => window.location.reload()} actionIcon={<IconRefresh size={16} />} secondaryActionLabel={t`Go to start page`} secondaryActionTo="/"
      secondaryActionIcon={<IconArrowLeft size={16} />}
    />
  )
}
interface CatcherProps { children: ReactNode; fallback: ReactNode; pathname: string }
interface CatcherState { failed: boolean; failedAt: string | null }

class Catcher extends Component<CatcherProps, CatcherState> {
  state: CatcherState = { failed: false, failedAt: null }
  static getDerivedStateFromError() { return { failed: true } }
  static getDerivedStateFromProps(props: CatcherProps, state: CatcherState) {
    if (!state.failed) return null
    if (state.failedAt === null) return { failedAt: props.pathname }
    if (state.failedAt !== props.pathname) return { failed: false, failedAt: null }
    return null
  }
  componentDidCatch(error: unknown) { console.error('Route render failed', error) }
  render() { return this.state.failed ? this.props.fallback : this.props.children }
}
