import { NotificationsSection } from '../../../components/NotificationsSection'
import { ImportListSettingsSection, KavitaCard, ScrobbleSection } from '../IntegrationCards'
import { SettingsGroup, SettingsPlace } from '../SettingsGroup'
import { SuwayomiCard } from '../SuwayomiCards'

/** What reads along with Maki, the trackers it sends progress to, and where it sends notifications. */
export function Layout() {
  return (
    <>
      <SettingsGroup section="apps">
        <SettingsPlace entry="kavita" as="fold">
          <KavitaCard />
        </SettingsPlace>
        <SettingsPlace entry="suwayomi" as="fold">
          <SuwayomiCard />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="trackers">
        <SettingsPlace entry="scrobbling" as="rows">
          <ScrobbleSection />
        </SettingsPlace>
        <SettingsPlace entry="import-lists" as="page">
          <ImportListSettingsSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="services">
        <SettingsPlace entry="notifications" as="rows">
          <NotificationsSection />
        </SettingsPlace>
      </SettingsGroup>
    </>
  )
}
