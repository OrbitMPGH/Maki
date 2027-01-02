import { Component, type ReactNode } from 'react'
import { Button } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { Callout } from './ui/Callout'

/**
 * Catches a render error in one section of a page (a Home rail) so a malformed payload takes down
 * that section alone, with a small inline error in its place, rather than the whole page. Retry
 * remounts the section, which refetches anything it owns.
 */
export class SectionErrorBoundary extends Component<
  {
    /** The section's name, so the notice says which one failed. */
    label?: string
    onError?: () => void
    children: ReactNode
  },
  { failed: boolean }
> {
  state = { failed: false }

  static getDerivedStateFromError() {
    return { failed: true }
  }

  componentDidCatch(error: unknown) {
    console.error('Section render failed', error)
    this.props.onError?.()
  }

  render() {
    return this.state.failed ? (
      <SectionErrorNotice label={this.props.label} onRetry={() => this.setState({ failed: false })} />
    ) : (
      this.props.children
    )
  }
}

function SectionErrorNotice({ label, onRetry }: { label?: string; onRetry: () => void }) {
  const { t } = useLingui()
  return (
    <Callout
      tone="danger"
      role="alert"
      title={label ? t`Couldn't load ${label}` : t`Couldn't load this section`}
      actions={
        <Button size="xs" variant="default" onClick={onRetry}>
          <Trans>Retry</Trans>
        </Button>
      }
    >
      {null}
    </Callout>
  )
}
