import { KeyboardShortcutsSection } from '../../../components/settings/KeyboardShortcutsSection'
import { OfflineReadingSection } from '../../../components/settings/OfflineReadingSection'
import { ProgressSection } from '../../../components/settings/ProgressSection'
import { RatingPromptsSection } from '../../../components/settings/RatingPromptsSection'
import { RatingsSection } from '../../../components/settings/RatingsSection'
import { ReadingProfilesSection } from '../../../components/settings/ReadingProfilesSection'
import { ReadingStatusSection } from '../../../components/settings/ReadingStatusSection'
import { KavitaSyncSection, KoreaderSyncSection, OpdsSection } from '../ReadingCards'
import { SettingsGroup, SettingsPlace } from '../SettingsGroup'

/** Reading: how chapters open, what is counted, and reading outside this browser, in four sections. */
export function Layout() {
  return (
    <>
      <SettingsGroup section="profiles">
        <SettingsPlace entry="reader" as="rows">
          <ReadingProfilesSection />
        </SettingsPlace>
        <SettingsPlace entry="keyboard-shortcuts" as="rows">
          <KeyboardShortcutsSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="goals">
        <SettingsPlace entry="progress" as="rows">
          <ProgressSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="rating">
        <SettingsPlace entry="rating-prompts" as="rows">
          <RatingPromptsSection />
        </SettingsPlace>
        <SettingsPlace entry="ratings" as="page">
          <RatingsSection />
        </SettingsPlace>
        <SettingsPlace entry="reading-status" as="page">
          <ReadingStatusSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="elsewhere">
        <SettingsPlace entry="opds" as="page">
          <OpdsSection />
        </SettingsPlace>
        <SettingsPlace entry="koreader-sync" as="page">
          <KoreaderSyncSection />
        </SettingsPlace>
        <SettingsPlace entry="kavita-sync" as="page">
          <KavitaSyncSection />
        </SettingsPlace>
        <SettingsPlace entry="offline-reading" as="page">
          <OfflineReadingSection />
        </SettingsPlace>
      </SettingsGroup>
    </>
  )
}
