import { memo, Suspense } from 'react'
import { Skeleton } from '@mantine/core'
import { useLabel } from '../../i18n-context'
import type { SettingsEntry } from './registry'
import { TAB_CHUNKS } from './tabChunks'
import AccountTabSection from './tabs/AccountTabSection'

/** One card by its entry, from its tab's chunk. */
export const SettingsEntrySection = memo(function SettingsEntrySection({ entry }: { entry: SettingsEntry }) {
  const renderLabel = useLabel()
  const chunk = TAB_CHUNKS[entry.tab]
  if (!chunk) {
    return <AccountTabSection id={entry.id} />
  }
  // A cold tab still shows each card's heading above a card-shaped block, not a bare bar.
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
