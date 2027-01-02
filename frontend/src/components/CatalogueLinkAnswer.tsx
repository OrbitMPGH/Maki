import { useState } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { Button } from '@mantine/core'
import { useQueryClient } from '@tanstack/react-query'
import type { CatalogueLink } from '../api/hooks'
import { useAuth } from '../auth/AuthProvider'
import { ensureCatalogGroup } from '../i18n'
import { IconRefresh } from '../lib/icons'
import { LazyWindow } from './LazyOverlay'
import { retryableLazy } from '../lib/retryableLazy'
import { Callout } from './ui/Callout'
import { EmptyState } from './ui/EmptyState'

const LazyManageSourcesModal = retryableLazy(() =>
  Promise.all([import('../pages/settings/ManageSourcesModal'), ensureCatalogGroup('settings')]).then(([m]) => ({
    default: m.ManageSourcesModal,
  })),
)

/** The page a pasted link led to, when no series is certainly the one. Sits above the suggestions. */
export function LinkSuggestionNote({ link, byCreators }: { link: CatalogueLink; byCreators: boolean }) {
  const { site, title } = link
  return (
    <Callout tone="info" role="status" mb="md">
      {!title ? (
        // A limited account is not told the name of a page whose rating nobody knows.
        byCreators ? (
          <Trans>No sure match for this page. These are the closest by title and by the creators {site} names.</Trans>
        ) : (
          <Trans>No sure match for this page. These have the closest titles.</Trans>
        )
      ) : byCreators ? (
        <Trans>
          No sure match for <strong>{title}</strong>. These are the closest by title and by the creators {site} names.
        </Trans>
      ) : (
        <Trans>
          No sure match for <strong>{title}</strong>. These have the closest titles.
        </Trans>
      )}
    </Callout>
  )
}

/** Why a pasted link brought up nothing, and what to do instead. */
export function LinkWithoutMatch({
  link,
  url,
  retrying,
  onRetry,
}: {
  link: CatalogueLink
  url: string
  retrying: boolean
  onRetry: () => void
}) {
  const { t } = useLingui()
  const { can } = useAuth()
  const queryClient = useQueryClient()
  const [managing, setManaging] = useState(false)
  const isAdmin = can('Admin')
  const { site, title } = link

  const askAgain = () => void queryClient.invalidateQueries({ queryKey: ['discover-search'] })
  const closeManager = () => {
    setManaging(false)
    askAgain()
  }

  switch (link.status) {
    case 'failed':
      return (
        <Callout
          tone="danger"
          role="alert"
          mb="md"
          actions={
            <Button size="xs" variant="default" leftSection={<IconRefresh size={16} />} loading={retrying} onClick={onRetry}>
              <Trans>Retry</Trans>
            </Button>
          }
        >
          <Trans>Could not read this page on {site}.</Trans>
        </Callout>
      )
    case 'unknownSite':
      return (
        <>
          <EmptyState
            title={t`No source reads ${site}`}
            description={t`Search by the title or the author instead.`}
            actionLabel={isAdmin ? t`Set up this site as a source` : undefined}
            onAction={isAdmin ? () => setManaging(true) : undefined}
          />
          <LazyWindow>
            {managing && (
              <LazyManageSourcesModal
                opened
                onClose={() => setManaging(false)}
                wizard={{ setupUrl: url }}
                closeWithWizard
                onCustomSaved={askAgain}
              />
            )}
          </LazyWindow>
        </>
      )
    case 'notSeries':
      return (
        <EmptyState
          title={t`No series in this link`}
          description={t`Open the page of the series on ${site} and copy its address.`}
        />
      )
    case 'sourceOff':
      return (
        <>
          <EmptyState
            title={t`${site} is switched off`}
            description={t`Search by the title or the author instead.`}
            actionLabel={isAdmin ? t`Manage sources` : undefined}
            onAction={isAdmin ? () => setManaging(true) : undefined}
          />
          <LazyWindow>
            {managing && (
              <LazyManageSourcesModal opened onClose={closeManager} />
            )}
          </LazyWindow>
        </>
      )
    case 'restricted':
      return (
        <EmptyState
          title={t`Above your content rating`}
          description={t`Your account does not show series with this one's rating.`}
        />
      )
    default:
      return (
        <EmptyState
          title={t`Not in the catalogue`}
          description={title ? t`Nothing matches "${title}" or its creators.` : t`The catalogue does not have this ${site} series.`}
        />
      )
  }
}
