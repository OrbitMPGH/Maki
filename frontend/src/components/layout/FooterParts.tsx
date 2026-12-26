import { useState, useSyncExternalStore, type ReactNode } from 'react'
import { Text } from '@mantine/core'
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
import { Tooltip } from '../ui/Tooltip'
import { Menu } from '../ui/Menu'

/**
 * What stands under the navigation: the sidebar's foot and the phone's Menu sheet draw the same parts.
 * Their styles hang on a `.nav-footer` around them.
 */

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

/** Only an admin can act on an update, so only an admin is told about one. */
function useUpdate() {
  const { can } = useAuth()
  const admin = can('Admin')
  const { data: update } = useUpdateStatus(admin)
  const skipped = useSyncExternalStore(subscribeSkippedVersion, getSkippedVersion)
  const latestVersion = admin && update?.updateAvailable ? (update.latestVersion ?? null) : null
  return { latestVersion, isSkipped: latestVersion !== null && skipped === latestVersion, releaseUrl: update?.releaseUrl }
}

/** A new version, or else the request for a star. Each goes with its X. */
export function FooterNotice() {
  const { t } = useLingui()
  const { latestVersion, isSkipped, releaseUrl } = useUpdate()
  const [starDismissed, setStarDismissed] = useState(readStarDismissed)

  const dismissStar = () => {
    setStarDismissed(true)
    try {
      localStorage.setItem(STAR_DISMISSED_KEY, '1')
    } catch {
      /* private mode: dismissed for this visit only */
    }
  }

  if (latestVersion && !isSkipped) {
    return (
      <div className="nav-footer-notice">
        <a
          href={releaseUrl ?? `${REPO_URL}/releases`}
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
    )
  }
  if (starDismissed) return null
  return (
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
  )
}

const isUnofficial = (version: string) => /-(dev|nightly)/.test(version)

export function FooterVersion() {
  const { data: version } = useAppVersion()
  const { latestVersion, isSkipped } = useUpdate()
  if (!version) return null
  return (
    <div className="nav-footer-row">
      <VersionLabel
        version={version}
        unofficial={isUnofficial(version)}
        latestVersion={latestVersion}
        isSkipped={isSkipped}
      />
    </div>
  )
}

export function HelpMenu() {
  const { data } = useAppVersion()
  const runningVersion = data ?? null
  const version = runningVersion && !isUnofficial(runningVersion) ? runningVersion : null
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
