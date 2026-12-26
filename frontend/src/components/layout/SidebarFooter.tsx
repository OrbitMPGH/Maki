import type { ReactNode } from 'react'
import { UserMenu } from '../UserMenu'
import { FooterNotice, FooterVersion, HelpMenu } from './FooterParts'

export default function SidebarFooter({
  onNavigate,
  actions,
}: {
  onNavigate?: () => void
  /** Icon buttons drawn beside the account row. */
  actions?: ReactNode
}) {
  return (
    <div className="nav-footer">
      <div className="nav-footer-account">
        <UserMenu onNavigate={onNavigate} />
        {actions}
      </div>
      <FooterNotice />
      <HelpMenu />
      <FooterVersion />
    </div>
  )
}
