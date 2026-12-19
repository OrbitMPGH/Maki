import { useState, useSyncExternalStore, type ReactNode } from 'react'
import { Menu, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import {
  IconArrowUpRight,
  IconBook,
  IconBug,
  IconChevronUp,
  IconHelpCircle,
  IconMegaphone,
  IconMessages,
  IconStarFilled,
  IconX,
} from '../../lib/icons'
import { useAppVersion, useUpdateStatus } from '../../api/hooks'
import { useAuth } from '../../auth/AuthProvider'
import { getSkippedVersion, setSkippedVersion, subscribeSkippedVersion } from '../../lib/updateSkip'
import { UserMenu } from '../UserMenu'
import { Tooltip } from '../ui/Tooltip'

const REPO_URL = 'https://github.com/OrbitMPGH/Maki'
const STAR_DISMISSED_KEY = 'star-nudge-dismissed'

function readStarDismissed(): boolean {
  try { return localStorage.getItem(STAR_DISMISSED_KEY) === '1' } catch { return false }
}

export default function SidebarFooter({ onNavigate, actions }: { onNavigate?: () => void; actions?: ReactNode }) {
  const { t } = useLingui()
  const { data: version } = useAppVersion()
  const { can } = useAuth()
  const { data: update } = useUpdateStatus(can('Admin'))
  const skipped = useSyncExternalStore(subscribeSkippedVersion, getSkippedVersion)
  const [starDismissed, setStarDismissed] = useState(readStarDismissed)

  const latestVersion = update?.latestVersion ?? null
  const updateAvailable = can('Admin') && !!update?.updateAvailable && !!latestVersion
  const isSkipped = updateAvailable && skipped === latestVersion
  const showUpdate = updateAvailable && !isSkipped
  const showStar = !showUpdate && !starDismissed

  const dismissStar = () => {
    setStarDismissed(true)
    try { localStorage.setItem(STAR_DISMISSED_KEY, '1') } catch { /* private mode */ }
  }

  const unofficial = version ? /-(dev|nightly)/.test(version) : false
  const notice = showUpdate && latestVersion
    ? {
        href: update?.releaseUrl ?? `${REPO_URL}/releases`,
        label: <Trans>Update {latestVersion} available</Trans>,
        dismissLabel: t`Skip ${latestVersion}`,
        onDismiss: () => setSkippedVersion(latestVersion),
      }
    : showStar
      ? {
          href: REPO_URL,
          icon: <IconStarFilled size={13} className="nav-footer-star" />,
          label: <Trans>Star on GitHub</Trans>,
          dismissLabel: t`Dismiss`,
          onClick: dismissStar,
          onDismiss: dismissStar,
        }
      : null

  return (
    <div className="nav-footer">
      <div className="nav-footer-account">
        <UserMenu onNavigate={onNavigate} />
        {actions}
      </div>

      {notice && (
        <div className="nav-footer-notice">
          <a href={notice.href} target="_blank" rel="noreferrer" className="nav-footer-link" onClick={notice.onClick}>
            {notice.icon}
            {notice.label}
            <IconArrowUpRight size={16} />
          </a>
          <button
            type="button"
            className="nav-footer-dismiss"
            aria-label={notice.dismissLabel}
            title={notice.dismissLabel}
            onClick={notice.onDismiss}
          >
            <IconX size={12} />
          </button>
        </div>
      )}

      <HelpMenu version={version && !unofficial ? version : null} runningVersion={version ?? null} />

      {version && (
        <div className="nav-footer-row">
          <VersionLabel version={version} unofficial={unofficial} latestVersion={updateAvailable ? latestVersion : null} isSkipped={isSkipped} />
        </div>
      )}
    </div>
  )
}

function HelpMenu({ version, runningVersion }: { version: string | null; runningVersion: string | null }) {
  const bugReportUrl = `${REPO_URL}/issues/new?${new URLSearchParams({
    template: 'bug_report.yml',
    ...(runningVersion ? { version: runningVersion } : {}),
  })}`
  const item = (href: string, icon: ReactNode, label: ReactNode, description?: ReactNode) => (
    <Menu.Item component="a" href={href} target="_blank" rel="noreferrer" leftSection={icon}>
      <Text fz="sm" lh={1.3}>{label}</Text>
      {description && <Text fz="xs" c="var(--ink-3)" lh={1.3}>{description}</Text>}
    </Menu.Item>
  )

  return (
    <Menu position="top-start" withArrow offset={6} width={228}>
      <Menu.Target>
        <button type="button" className="nav-link nav-footer-help">
          <IconHelpCircle size={18} className="nav-icon" />
          <Trans>Help & feedback</Trans>
          <IconChevronUp size={12} className="nav-footer-chevron" />
        </button>
      </Menu.Target>
      <Menu.Dropdown>
        {item(bugReportUrl, <IconBug size={16} />, <Trans>Report a bug</Trans>)}
        {item(`${REPO_URL}/discussions`, <IconMessages size={16} />, <Trans>Ask or suggest</Trans>, <Trans>GitHub Discussions.</Trans>)}
        {item(`${REPO_URL}#readme`, <IconBook size={16} />, <Trans>Documentation</Trans>)}
        <Menu.Divider />
        {item(REPO_URL, <IconStarFilled size={16} style={{ color: 'var(--rating)' }} />, <Trans>Star on GitHub</Trans>)}
        {version
          ? item(`${REPO_URL}/releases/tag/v${version}`, <IconMegaphone size={16} />, <Trans>What's new in v{version}</Trans>)
          : item(`${REPO_URL}/releases`, <IconMegaphone size={16} />, <Trans>Release notes</Trans>)}
      </Menu.Dropdown>
    </Menu>
  )
}

function VersionLabel({ version, unofficial, latestVersion, isSkipped }: {
  version: string
  unofficial: boolean
  latestVersion: string | null
  isSkipped: boolean
}) {
  const { t } = useLingui()
  const shown = version.replace(/-nightly\.\d+-/, '-nightly ')
  const tooltip = unofficial
    ? `${t`Unofficial build (not a tagged release)`}: v${version}`
    : latestVersion && isSkipped
      ? t`${latestVersion} available, skipped`
      : latestVersion
        ? t`Maki ${latestVersion} available`
        : t`Maki ${version}`

  return (
    <Tooltip label={tooltip}>
      {latestVersion ? (
        <button type="button" className="nav-footer-version nav-footer-version-button" onClick={() => setSkippedVersion(null)}>
          <span className="nav-footer-dot" />
          <span className="nav-footer-version-text">v{shown}</span>
        </button>
      ) : (
        <span className="nav-footer-version">
          <span className="nav-footer-version-text">v{shown}</span>
        </span>
      )}
    </Tooltip>
  )
}
