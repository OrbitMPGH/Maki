import { Trans } from '@lingui/react/macro'
import { QualityFormatsSection, UpgradeProfilesSection } from '../../../components/settings/UpgradeProfilesSection'
import {
  DownloadQueueSection,
  ReadFileCleanupSection,
  SourceLanguageSection,
  SourcePrioritySection,
  UpgradeScanSection,
  VolumeReleasesSection,
} from '../DownloadCards'
import { SettingsGroup, SettingsPlace } from '../SettingsGroup'
import type { TabLayout } from '../tabChunks'
import { ConnectionsGroup } from './DownloadsTabConnections'

/** Where chapters come from, what that goes through, how they are queued, and when a better copy replaces one. */
export const Layout: TabLayout = ({ shown }) => (
  <>
    <SettingsGroup section="sources">
      <SettingsPlace entry="sources" as="rows">
        <SourcePrioritySection />
      </SettingsPlace>
      <SettingsPlace entry="languages" as="page">
        <SourceLanguageSection />
      </SettingsPlace>
    </SettingsGroup>
    {/* It asks for every service's settings, which only an admin gets. */}
    {shown.has('flaresolverr') && <ConnectionsGroup />}
    <SettingsGroup section="queue">
      <SettingsPlace entry="downloads" as="rows">
        <DownloadQueueSection />
      </SettingsPlace>
      <SettingsPlace entry="read-cleanup" as="page">
        <ReadFileCleanupSection />
      </SettingsPlace>
    </SettingsGroup>
    <SettingsGroup
      section="quality"
      note={<Trans>Pin a quality profile to a series from its Quality profile menu.</Trans>}
    >
      <SettingsPlace entry="upgrades" as="rows">
        <UpgradeScanSection />
      </SettingsPlace>
      <SettingsPlace entry="profiles" as="rows">
        <UpgradeProfilesSection />
      </SettingsPlace>
      <SettingsPlace entry="formats" as="page">
        <QualityFormatsSection />
      </SettingsPlace>
      <SettingsPlace entry="volume-releases" as="page">
        <VolumeReleasesSection />
      </SettingsPlace>
    </SettingsGroup>
  </>
)
