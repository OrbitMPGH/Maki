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

export { Layout } from './PreferencesTabLayout'

export default function PreferencesTabSection({ id }: { id: string }) {
  switch (id) {
    case 'appearance':
      return <AppearanceSection />
    case 'accessibility':
      return <AccessibilitySection />
    case 'series-cards':
      return <SeriesCardsSection />
    case 'language':
      return <LanguageSection />
    case 'title-language':
      return <TitleLanguageSection />
    case 'discover-rating':
      return <DiscoverSection />
    case 'home-screen':
      return <HomeSectionsSection />
    case 'series-page':
      return <SeriesPageSection />
    case 'notification-prefs':
      return <NotificationPrefsSection />
    case 'push-notifications':
      return <PushNotificationsSection />
    default:
      return null
  }
}
