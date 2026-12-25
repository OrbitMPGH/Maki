import { Avatar, Badge, Menu, Text, UnstyledButton } from '@mantine/core'
import { IconLogout, IconSelector, IconSettings, IconShieldLock } from '../lib/icons'
import { useNavigate } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { useLogout } from '../api/auth'
import { useProgressSummary } from '../api/hooks'
import { useAuth } from '../auth/AuthProvider'
import { formatNumber } from '../format'
import { ProgressBar } from './ui/ProgressBar'

/** Two initials from the display name, or the username. */
function initials(name: string): string {
  const parts = name.trim().split(/\s+/).filter(Boolean)
  if (parts.length === 0) return '?'
  if (parts.length === 1) return parts[0].slice(0, 2).toUpperCase()
  return (parts[0][0] + parts[1][0]).toUpperCase()
}

/** The account row at the foot of the sidebar: who is signed in, their level, and the account menu. */
export function UserMenu({ onNavigate }: { onNavigate?: () => void }) {
  const { t } = useLingui()
  const { me } = useAuth()
  const navigate = useNavigate()
  const logout = useLogout()
  const { data: progress } = useProgressSummary(undefined, !!me)

  if (!me) return null

  const name = me.displayName?.trim() || me.userName
  const level = progress?.enabled ? progress.level : null
  const levelNumber = level?.level ?? 0
  const nextLevel = levelNumber + 1
  const intoLevel = formatNumber(level?.intoLevel ?? 0)
  const levelSpan = formatNumber(level?.levelSpan ?? 0)

  return (
    <Menu position="top-start" width={220} offset={6} withinPortal>
      <Menu.Target>
        <UnstyledButton className="nav-user">
          <Avatar radius="xl" size={30} color="brand" variant="filled" className="nav-user-avatar">
            {initials(name)}
          </Avatar>
          <span className="nav-user-body">
            <span className="nav-user-name">{name}</span>
            {level && (
              <span className="nav-user-level tnum">
                <Trans>Level {levelNumber}</Trans>
                <ProgressBar
                  kind="read"
                  value={level.intoLevel}
                  max={level.levelSpan}
                  size={3}
                  label={t`${intoLevel} / ${levelSpan} XP to level ${nextLevel}`}
                  className="nav-user-xp"
                />
              </span>
            )}
          </span>
          <IconSelector size={16} className="nav-user-chevron" />
        </UnstyledButton>
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Label>
          <Text fz="sm" fw={600} truncate>
            {name}
          </Text>
          {me.isAdmin && (
            <Badge size="xs" variant="light" mt={4} leftSection={<IconShieldLock size={10} />}>
              <Trans>Administrator</Trans>
            </Badge>
          )}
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
