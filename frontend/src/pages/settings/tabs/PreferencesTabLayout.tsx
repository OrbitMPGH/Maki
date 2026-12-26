import { NotificationPrefsSection } from '../../../components/settings/NotificationPrefsSection'
import { PushNotificationsSection } from '../../../components/settings/PushNotificationsSection'
import { AccessibilitySection } from '../AccessibilitySection'
import {
  AppearanceSection,
  DiscoverSection,
  HomeSectionsSection,
  LanguageSection,
  SeriesCardsSection,
  SeriesPageSection,
  TitleLanguageSection,
} from '../PreferenceCards'
import { SettingsGroup, SettingsPlace } from '../SettingsGroup'

/** Preferences: how Maki looks and what it shows, in five sections. */
export function Layout() {
  return (
    <>
      <SettingsGroup section="look">
        <SettingsPlace entry="appearance" as="rows">
          <AppearanceSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="covers">
        <SettingsPlace entry="series-cards" as="rows">
          <SeriesCardsSection />
        </SettingsPlace>
        <SettingsPlace entry="home-screen" as="rows">
          <HomeSectionsSection />
        </SettingsPlace>
        <SettingsPlace entry="series-page" as="page">
          <SeriesPageSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="language">
        <SettingsPlace entry="language" as="rows">
          <LanguageSection />
        </SettingsPlace>
        <SettingsPlace entry="title-language" as="rows">
          <TitleLanguageSection />
        </SettingsPlace>
        <SettingsPlace entry="discover-rating" as="rows">
          <DiscoverSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="alerts">
        <SettingsPlace entry="notification-prefs" as="rows">
          <NotificationPrefsSection />
        </SettingsPlace>
        <SettingsPlace entry="push-notifications" as="rows">
          <PushNotificationsSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="access">
        <SettingsPlace entry="accessibility" as="rows">
          <AccessibilitySection />
        </SettingsPlace>
      </SettingsGroup>
    </>
  )
}
