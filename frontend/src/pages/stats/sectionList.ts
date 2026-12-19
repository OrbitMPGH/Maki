import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { IconBook2, IconBooks, IconChartLine, IconClock, IconHeart, IconTrophy, type Icon } from '../../lib/icons'

export type StatsSectionKey = 'reading' | 'rhythm' | 'taste' | 'habits' | 'library' | 'progress'

export interface StatsSectionDef {
  key: StatsSectionKey
  label: MessageDescriptor
  icon: Icon
  railChip?: MessageDescriptor
}

export const STATS_SECTIONS: StatsSectionDef[] = [
  { key: 'reading', label: msg`Reading`, icon: IconBook2 },
  { key: 'rhythm', label: msg`Rhythm`, icon: IconClock },
  { key: 'taste', label: msg`Taste`, icon: IconHeart },
  { key: 'habits', label: msg`Habits`, icon: IconChartLine },
  {
    key: 'library',
    label: msg`Library`,
    icon: IconBooks,
    railChip: msg({ message: `everyone`, comment: `Beside the Library link: that section covers the whole instance, not one reader.` }),
  },
  { key: 'progress', label: msg`Progress`, icon: IconTrophy },
]

export const sectionElementId = (key: StatsSectionKey) => `stats-${key}`
export const isStatsSectionKey = (value: string | null): value is StatsSectionKey => STATS_SECTIONS.some((s) => s.key === value)
