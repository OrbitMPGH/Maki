import { Trans } from '@lingui/react/macro'
import { NetworkSection } from '../../../components/settings/SecuritySection'
import { LogsSection } from '../LogsSection'
import { ServerFigures, ServerJobs, ServerUptime, SetupGuideSection } from '../ServerOverview'
import { SettingsGroup, SettingsPlace } from '../SettingsGroup'
import { BackupSection, HealthSettingsSection, ImageCacheSection, UpdatesSection } from '../SystemCards'

/** The System tab in sections. */
export function Layout() {
  return (
    <>
      <SettingsGroup section="server" actions={<ServerUptime />}>
        <ServerFigures />
        <SettingsPlace entry="updates" as="page">
          <UpdatesSection />
        </SettingsPlace>
        <SettingsPlace entry="setup-guide" as="rows">
          <SetupGuideSection />
        </SettingsPlace>
        <ServerJobs />
      </SettingsGroup>
      <SettingsGroup section="backups" note={<Trans>Backups hold API keys and passwords in plain text.</Trans>}>
        <SettingsPlace entry="backup" as="rows">
          <BackupSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="logs">
        <SettingsPlace entry="logs" as="rows">
          <LogsSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="network">
        <SettingsPlace entry="network" as="page">
          <NetworkSection />
        </SettingsPlace>
        <SettingsPlace entry="image-cache" as="page">
          <ImageCacheSection />
        </SettingsPlace>
        <SettingsPlace entry="health" as="page">
          <HealthSettingsSection />
        </SettingsPlace>
      </SettingsGroup>
    </>
  )
}
