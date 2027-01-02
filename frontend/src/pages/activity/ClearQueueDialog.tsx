import { Plural, Trans } from '@lingui/react/macro'
import { ConfirmDialog } from '../../components/ui/ConfirmDialog'
import type { QueueTabState } from './useQueueTab'

/** What "Clear queue" asks first. The page draws it, because its header offers that on every tab. */
export function ClearQueueDialog({ list }: { list: QueueTabState }) {
  const { clear, clearConfirmOpen, setClearConfirmOpen, summary, importingReleases, clearing, clearable } = list
  return (
    <ConfirmDialog
      opened={clearConfirmOpen}
      onClose={() => setClearConfirmOpen(false)}
      title={
        <Plural
          value={clearable}
          one="Clear # queued download?"
          other="Clear # queued downloads?"
        />
      }
      items={[
        ...(clearing?.waiting === 0
          ? []
          : [
              {
                effect: 'goes' as const,
                label: clearing ? (
                  <Plural value={clearing.waiting} one="# waiting download" other="# waiting downloads" />
                ) : (
                  <Trans>Waiting downloads</Trans>
                ),
                note:
                  summary && summary.failed + summary.awaitingImport > 0 ? (
                    <Trans>Failed ones and releases waiting for review go too.</Trans>
                  ) : undefined,
              },
            ]),
        ...(clearing?.running === 0
          ? []
          : [
              {
                effect: 'goes' as const,
                label: clearing ? (
                  <Plural value={clearing.running} one="# download in progress" other="# downloads in progress" />
                ) : (
                  <Trans>Downloads in progress</Trans>
                ),
                note: clearing?.running === 1 ? <Trans>It is cancelled.</Trans> : <Trans>They are cancelled.</Trans>,
              },
            ]),
        { effect: 'stays', label: <Trans>Everything already downloaded</Trans> },
        ...(importingReleases > 0
          ? [{ effect: 'stays' as const, label: <Trans>A release being imported finishes</Trans> }]
          : []),
      ]}
      confirmLabel={<Trans>Clear queue</Trans>}
      loading={clear.isPending}
      onConfirm={() => {
        clear.mutate(undefined, { onSuccess: () => setClearConfirmOpen(false) })
      }}
    />
  )
}
