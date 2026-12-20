import { useId } from 'react'
import { Link } from 'react-router-dom'
import { Button, Title } from '@mantine/core'
import { Trans } from '@lingui/react/macro'
import { IconArrowRight, IconCompass } from '../../lib/icons'

export type HomeSeparation = 'none' | 'break' | 'well' | 'tagged'

export function DiscoverZone({ variant, discoverLink, children }:  { variant: 'break' | 'well'; discoverLink: boolean; children: React.ReactNode }) {
  const titleId = useId()
  return (
    <section className="home-zone" data-variant={variant} aria-labelledby={titleId}>
      <div className="home-zone-head">
        <span className="home-zone-icon" aria-hidden> <IconCompass size={22} /> </span>
        <div className="home-zone-text"><Title order={2} id={titleId} className="home-zone-title"><Trans>Not in your library yet</Trans></Title></div>
        {discoverLink && (
          <Button component={Link} to="/discover" variant="light" size="compact-sm" rightSection={<IconArrowRight size={16} />} className="home-zone-action">
            <Trans>Open Discover</Trans>
          </Button>
        )}
      </div>
      {children}
    </section>
  )
}
