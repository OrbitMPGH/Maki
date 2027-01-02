import { Avatar, Badge, Text, UnstyledButton } from '@mantine/core'
import { IconLogout, IconSelector, IconSettings, IconShieldLock } from '../lib/icons'
import { useNavigate } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { useLogout, type Me } from '../api/auth'
import { useProgressSummary } from '../api/hooks'
import { useAuth } from '../auth/AuthProvider'
import { ProgressBar } from './ui/ProgressBar'
import { Menu } from './ui/Menu'

/** Two initials from the display name, or the username. */
function initials(name: string): string {
  const parts = name.trim().split(/\s+/).filter(Boolean)
  if (parts.length === 0) return '?'
  if (parts.length === 1) return parts[0].slice(0, 2).toUpperCase()
  return (parts[0][0] + parts[1][0]).toUpperCase()
}

const nameOf = (me: Me) => me.displayName?.trim() || me.userName

export function UserAvatar({ me, size = 30 }: { me: Me; size?: number }) {
  return (
    <Avatar radius="xl" size={size} color="brand" variant="filled" className="nav-user-avatar">
      {initials(nameOf(me))}
    </Avatar>
  )
}

/** The name, and under it the level while progress is on. */
export function UserNameAndLevel({ me }: { me: Me }) {
  const { data: progress } = useProgressSummary()
  const level = progress?.enabled ? progress.level : null
  const levelNumber = level?.level ?? 0
  return (
    <span className="nav-user-body">
      <span className="nav-user-name">{nameOf(me)}</span>
      {level && (
        <span className="nav-user-level">
          <Trans>Level {levelNumber}</Trans>
          <ProgressBar kind="read" value={level.intoLevel} max={level.levelSpan} size={3} className="nav-user-xp" />
        </span>
      )}
    </span>
  )
}

export function AdministratorBadge({ mt }: { mt?: number }) {
  return (
    <Badge size="xs" variant="light" mt={mt} leftSection={<IconShieldLock size={10} />}>
      <Trans>Administrator</Trans>
    </Badge>
  )
}

/**
 * Who is signed in, and the account menu. A row with the name and level at the foot of the sidebar;
 * `compact` is the avatar alone, at the end of the phone's top bar.
 */
export function UserMenu({ onNavigate, compact }: { onNavigate?: () => void; compact?: boolean }) {
  const { me } = useAuth()
  const { t } = useLingui()
  const navigate = useNavigate()
  const logout = useLogout()

  if (!me) return null

  const name = nameOf(me)

  return (
    <Menu position={compact ? 'bottom-end' : 'top-start'} width={220} offset={6} withinPortal sheetTitle={name}>
      <Menu.Target>
        {compact ? (
          <UnstyledButton className="app-header-user" aria-label={t`Account menu, ${name}`}>
            <UserAvatar me={me} />
          </UnstyledButton>
        ) : (
          <UnstyledButton className="nav-user">
            <UserAvatar me={me} />
            <UserNameAndLevel me={me} />
            <IconSelector size={16} className="nav-user-chevron" />
          </UnstyledButton>
        )}
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Label>
          <Text fz="sm" fw={600} truncate>
            {name}
          </Text>
          {me.isAdmin && <AdministratorBadge mt={4} />}
        </Menu.Label>
        <Menu.Divider />
        <Menu.Item
          leftSection={<IconSettings size={16} />}
          onClick={() => {
            onNavigate?.()
            navigate('/settings?tab=account&s=sign-in')
          }}
        >
          <Trans>My account</Trans>
        </Menu.Item>
        <Menu.Item
          color="var(--danger)"
          leftSection={<IconLogout size={16} />}
          // No navigation afterwards: clearing the cached identity re-renders AuthGate into the
          // login screen on its own, and the query cache is dropped so nothing of this user's
          // library is left behind for whoever signs in next.
          onClick={() => logout.mutate()}
        >
          <Trans>Sign out</Trans>
        </Menu.Item>
      </Menu.Dropdown>
    </Menu>
  )
}
