import { memo, Suspense } from 'react'
import { Skeleton } from '@mantine/core'
import { useLabel } from '../../i18n-context'
import type { SettingsEntry, SettingsSectionDef, SettingsTabKey } from './registry'
import { TAB_CHUNKS } from './tabChunks'
import AccountTabSection from './tabs/AccountTabSection'

/** One card by its entry, from its tab's chunk. */
export const SettingsEntrySection = memo(function SettingsEntrySection({ entry }: { entry: SettingsEntry }) {
  const renderLabel = useLabel()
  const chunk = TAB_CHUNKS[entry.tab]
  if (!chunk) {
    return <AccountTabSection id={entry.id} />
  }
  // A cold card still shows each card's heading above a card-shaped block, not a bare bar.
  return (
    <Suspense
      fallback={
        <section className="settings-section" aria-busy="true">
          <div className="settings-section-head">
            <h2 className="settings-section-title">{renderLabel(entry.title)}</h2>
          </div>
          <Skeleton h={140} radius="md" />
        </section>
      }
    >
      <chunk.Section id={entry.id} />
    </Suspense>
  )
})

/**
 * A tab in sections while its code loads: the headings it will have, each over a block the size of its
 * rows, for the eye only. The hidden card only asks for that code; once it is in, the tab's `Layout` takes this place.
 */
export function SettingsTabWait({
  tab,
  sections,
  entries,
}: {
  tab: SettingsTabKey
  sections: SettingsSectionDef[]
  entries: SettingsEntry[]
}) {
  const renderLabel = useLabel()
  const Card = TAB_CHUNKS[tab]!.Section
  return (
    <Suspense
      fallback={sections.map((section) => (
        <section key={section.id} className="settings-group" aria-busy="true" aria-hidden>
          <div className="settings-group-head">
            <section.icon size={20} className="settings-group-icon" aria-hidden />
            <h2 className="settings-section-title">{renderLabel(section.title)}</h2>
          </div>
          <Skeleton h={62 * Math.max(1, entries.filter((e) => e.section === section.id).length)} radius="md" />
        </section>
      ))}
    >
      <div hidden>
        <Card id={entries[0]!.id} />
      </div>
    </Suspense>
  )
}
