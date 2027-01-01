import type { ReactNode } from 'react'
import { Button } from '@mantine/core'
import { Link, useLocation } from 'react-router-dom'
import { useLingui } from '@lingui/react'
import { plural } from '@lingui/core/macro'
import { Trans, useLingui as useLinguiMacro } from '@lingui/react/macro'
import { useLogout } from '../../api/auth'
import { useQueueSummary } from '../../api/hooks'
import { queueDownloading } from '../../api/queue'
import { useAuth } from '../../auth/AuthProvider'
import { IconLogout } from '../../lib/icons'
import { isActive, isInSection, type NavItem } from '../../nav'
import { Sheet } from '../ui/Sheet'
import { AdministratorBadge, UserAvatar, UserNameAndLevel } from '../UserMenu'
import { FooterNotice, FooterVersion, HelpMenu } from './FooterParts'
import '../../styles/phone-bar.css'

/** Path → how many wait there. A zero or missing entry says nothing. */
export type NavBadges = Record<string, { count: number; tone?: 'warn' | 'danger' }>

/**
 * The phone's Menu sheet: every place the bar has no room for, and what stands at the foot of the sidebar
 * on a wide window. It stands on the bar, which stays usable.
 */
export function PhoneMenu({
  opened,
  onClose,
  onGo,
  onExited,
  items,
  badges,
}: {
  opened: boolean
  onClose: () => void
  /** A link in it was followed. */
  onGo: () => void
  onExited: () => void
  items: NavItem[]
  badges: NavBadges
}) {
  const { t } = useLinguiMacro()
  return (
    <Sheet
      opened={opened}
      onClose={onClose}
      onExited={onExited}
      title={t`Menu`}
      titleHidden
      bottomInset="var(--phone-bar-h)"
    >
      <div className="phone-menu">
        <Account onGo={onGo} />
        <Places items={items} badges={badges} onGo={onGo} />
        <div className="nav-footer">
          <FooterNotice />
          <HelpMenu />
          <SignOut />
          <FooterVersion />
        </div>
      </div>
    </Sheet>
  )
}

function Account({ onGo }: { onGo: () => void }) {
  const { me } = useAuth()
  if (!me) return null
  return (
    <div className="phone-menu-account">
      <UserAvatar me={me} size={40} />
      <UserNameAndLevel me={me} />
      {me.isAdmin && <AdministratorBadge />}
      <Button component={Link} to="/settings?tab=account" variant="default" size="xs" flex="none" onClick={onGo}>
        <Trans>Account</Trans>
      </Button>
    </div>
  )
}

function Places({ items, badges, onGo }: { items: NavItem[]; badges: NavBadges; onGo: () => void }) {
  const { _ } = useLingui()
  const { pathname } = useLocation()
  const { data: queue } = useQueueSummary()
  const left = queue?.active ?? 0

  const noteOf = (path: string): ReactNode => {
    if (path === '/activity' && queueDownloading(queue) > 0) {
      return (
        <span className="phone-menu-place-note tnum" data-tone="info">
          {plural(left, { one: '# left', other: '# left' })}
        </span>
      )
    }
    const badge = badges[path]
    if (!badge?.count) return null
    return (
      <span className="phone-menu-place-note tnum" data-tone={badge.tone}>
        {badge.count > 99 ? '99+' : badge.count}
      </span>
    )
  }

  return (
    <div className="phone-menu-places">
      {items.map((item) => {
        const current = isActive(item, pathname)
        const active = isInSection(item, pathname)
        return (
          <Link
            key={item.path}
            to={item.path}
            className="phone-menu-place"
            data-active={active || undefined}
            aria-current={current ? 'page' : active ? 'true' : undefined}
            onClick={onGo}
          >
            <item.icon size={20} />
            <span className="phone-menu-place-text">
              <span className="phone-menu-place-label">{_(item.label)}</span> {noteOf(item.path)}
            </span>
          </Link>
        )
      })}
    </div>
  )
}

function SignOut() {
  const logout = useLogout()
  return (
    <button type="button" className="nav-link nav-footer-help" onClick={() => logout.mutate()}>
      <IconLogout size={18} className="nav-icon" />
      <Trans>Sign out</Trans>
    </button>
  )
}
