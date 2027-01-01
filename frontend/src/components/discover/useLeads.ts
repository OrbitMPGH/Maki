import { useMemo, useState } from 'react'
import type { MessageDescriptor } from '@lingui/core'
import type { RecommendationItem } from '../../api/hooks'
import { useLabel } from '../../i18n-context'
import { leadTags, type LeadMemory } from '../../lib/leadTags'
import { GENRE_LABELS } from '../CatalogueFilters'

const NONE: LeadMemory = { shown: [], leads: new Map() }

/**
 * The tag each card of a list leads with, ready to read. Only for picks from the reader's own shelf:
 * with series chosen by hand the reason speaks of those. Pass the whole list, not the part on screen.
 */
export function useLeads(items: RecommendationItem[], fromShelf: boolean): (item: RecommendationItem) => string | undefined {
  const label = useLabel()
  const [held] = useState<{ memory?: LeadMemory }>(() => ({}))
  const { leads } = useMemo(() => {
    if (!fromShelf) return NONE
    return (held.memory = leadTags(items, held.memory))
  }, [items, fromShelf, held])
  return ({ providerId }) => {
    const lead = leads.get(providerId)
    if (!lead) return undefined
    return lead.kind === 'genre' ? label((GENRE_LABELS[lead.name] as MessageDescriptor | undefined) ?? lead.name) : lead.name
  }
}
