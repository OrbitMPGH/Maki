import { KeyboardShortcutsSection } from '../../../components/settings/KeyboardShortcutsSection'
import { OfflineReadingSection } from '../../../components/settings/OfflineReadingSection'
import { ProgressSection } from '../../../components/settings/ProgressSection'
import { RatingPromptsSection } from '../../../components/settings/RatingPromptsSection'
import { RatingsSection } from '../../../components/settings/RatingsSection'
import { ReadingProfilesSection } from '../../../components/settings/ReadingProfilesSection'
import { ReadingStatusSection } from '../../../components/settings/ReadingStatusSection'
import { KavitaSyncSection, KoreaderSyncSection, OpdsSection } from '../ReadingCards'

export { Layout } from './ReadingTabLayout'

export default function ReadingTabSection({ id }: { id: string }) {
  switch (id) {
    case 'reader':
      return <ReadingProfilesSection />
    case 'keyboard-shortcuts':
      return <KeyboardShortcutsSection />
    case 'progress':
      return <ProgressSection />
    case 'rating-prompts':
      return <RatingPromptsSection />
    case 'ratings':
      return <RatingsSection />
    case 'reading-status':
      return <ReadingStatusSection />
    case 'opds':
      return <OpdsSection />
    case 'koreader-sync':
      return <KoreaderSyncSection />
    case 'offline-reading':
      return <OfflineReadingSection />
    case 'kavita-sync':
      return <KavitaSyncSection />
    default:
      return null
  }
}
