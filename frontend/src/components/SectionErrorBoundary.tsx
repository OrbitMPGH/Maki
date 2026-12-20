import { Component, type ReactNode } from 'react'
import { useLingui } from '@lingui/react/macro'
import { EmptyState } from './ui/EmptyState'

export class SectionErrorBoundary extends Component<
   { label?: string; children: ReactNode },
  { failed: boolean }
> {
  state = { failed: false }
  static getDerivedStateFromError() { return { failed: true } }
  componentDidCatch(error: unknown) { console.error('Section render failed', error) }
  render() { return this.state.failed ? (<SectionErrorNotice label={this.props.label} onRetry={() => this.setState({ failed: false })} />) : (this.props.children) }
}

function SectionErrorNotice({ label, onRetry }: { label?: string; onRetry: () => void }) {
  const { t } = useLingui()
  return <EmptyState compact title={label ? t`Couldn't load ${label}` : t`Couldn't load this section`} actionLabel={t`Retry`} onAction={onRetry} />
}
