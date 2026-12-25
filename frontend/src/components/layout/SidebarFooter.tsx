import { useState, useSyncExternalStore, type ReactNode } from 'react'
import { Menu, Text } from '@mantine/core'
import {
  IconArrowUpRight,
  IconBook,
  IconBug,
  IconChevronUp,
  IconHelpCircle,
  IconMessages,
  IconMegaphone,
  IconStarFilled,
  IconX,
} from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { useAppVersion, useUpdateStatus } from '../../api/hooks'
import { getSkippedVersion, setSkippedVersion, subscribeSkippedVersion } from '../../lib/updateSkip'
import { useAuth } from '../../auth/AuthProvider'
import { UserMenu } from '../UserMenu'
import { Tooltip } from '../ui/Tooltip'

const REPO_URL = 'https://github.com/OrbitMPGH/Maki'
const DOCS_URL = 'https://orbitmpgh.github.io/Maki/docs/'
const STAR_DISMISSED_KEY = 'star-nudge-dismissed'

function readStarDismissed(): boolean {
  try {
    return localStorage.getItem(STAR_DISMISSED_KEY) === '1'
  } catch {
    return false
  }
}

export default function SidebarFooter({
  onNavigate,
  actions,
}: {
  onNavigate?: () => void
  /** Icon buttons drawn beside the account row. */
  actions?: ReactNode
}) {
  const { t } = useLingui()
  const { data: version } = useAppVersion()
  // Only an admin can act on an update, so only an admin is told about one.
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
    try {
      localStorage.setItem(STAR_DISMISSED_KEY, '1')
    } catch {
      /* private mode: dismissed for this visit only */
    }
  }

  const unofficial = version ? /-(dev|nightly)/.test(version) : false
  const tagged = !!version && !unofficial

  return (
    <div className="nav-footer">
      <div className="nav-footer-account">
        <UserMenu onNavigate={onNavigate} />
        {actions}
      </div>

      {showUpdate && latestVersion ? (
        <div className="nav-footer-notice">
          <a
            href={update?.releaseUrl ?? `${REPO_URL}/releases`}
            target="_blank"
            rel="noreferrer"
            className="nav-footer-link"
          >
            <Trans>Update {latestVersion} available</Trans>
            <IconArrowUpRight size={16} />
          </a>
          <button
            type="button"
            className="nav-footer-dismiss"
            aria-label={t`Skip ${latestVersion}`}
            title={t`Skip ${latestVersion}`}
            onClick={() => setSkippedVersion(latestVersion)}
          >
            <IconX size={12} />
          </button>
        </div>
      ) : showStar ? (
        <div className="nav-footer-notice">
          <a
            href={REPO_URL}
            target="_blank"
            rel="noreferrer"
            className="nav-footer-link"
            onClick={dismissStar}
          >
            <IconStarFilled size={13} className="nav-footer-star" />
            <Trans>Star on GitHub</Trans>
            <IconArrowUpRight size={16} />
          </a>
          <button
            type="button"
            className="nav-footer-dismiss"
            aria-label={t`Dismiss`}
            title={t`Dismiss`}
            onClick={dismissStar}
          >
            <IconX size={12} />
          </button>
        </div>
      ) : null}

      <HelpMenu version={tagged ? version : null} runningVersion={version ?? null} />

      {version && (
        <div className="nav-footer-row">
          <VersionLabel
            version={version}
            unofficial={unofficial}
            latestVersion={updateAvailable ? latestVersion : null}
            isSkipped={isSkipped}
          />
        </div>
      )}
    </div>
  )
}

function HelpMenu({
  version,
  runningVersion,
}: {
  version: string | null
  runningVersion: string | null
}) {
  const bugReportUrl = `${REPO_URL}/issues/new?${new URLSearchParams({
    template: 'bug_report.yml',
    ...(runningVersion ? { version: runningVersion } : {}),
  })}`

  const menuItem = (
    href: string,
    icon: ReactNode,
    label: ReactNode,
    description?: ReactNode,
  ) => (
    <Menu.Item component="a" href={href} target="_blank" rel="noreferrer" leftSection={icon}>
      <Text fz="sm" lh={1.3}>
        {label}
      </Text>
      {description && (
        <Text fz="xs" c="var(--ink-3)" lh={1.3}>
          {description}
        </Text>
      )}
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
        {menuItem(
          bugReportUrl,
          <IconBug size={16} />,
          <Trans>Report a bug</Trans>,
        )}
        {menuItem(
          `${REPO_URL}/discussions`,
          <IconMessages size={16} />,
          <Trans>Ask or suggest</Trans>,
          <Trans>GitHub Discussions.</Trans>,
        )}
        {menuItem(DOCS_URL, <IconBook size={16} />, <Trans>Documentation</Trans>)}
        <Menu.Divider />
        {menuItem(
          REPO_URL,
          <IconStarFilled size={16} style={{ color: 'var(--rating)' }} />,
          <Trans>Star on GitHub</Trans>,
        )}
        {version
          ? menuItem(
              `${REPO_URL}/releases/tag/v${version}`,
              <IconMegaphone size={16} />,
              <Trans>What's new in v{version}</Trans>,
            )
          : menuItem(
              `${REPO_URL}/releases`,
              <IconMegaphone size={16} />,
              <Trans>Release notes</Trans>,
            )}
      </Menu.Dropdown>
    </Menu>
  )
}

function VersionLabel({
  version,
  unofficial,
  latestVersion,
  isSkipped,
}: {
  version: string
  unofficial: boolean
  latestVersion: string | null
  isSkipped: boolean
}) {
  const { t } = useLingui()
  // A nightly's build stamp ("-nightly.202610210024-") is too long for the sidebar; the tooltip keeps it.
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
        <button
          type="button"
          className="nav-footer-version nav-footer-version-button"
          onClick={() => setSkippedVersion(null)}
        >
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
