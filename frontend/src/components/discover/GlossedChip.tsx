import type { GlossaryOptions } from '../../lib/glossary/match'
import { GlossaryTip } from '../glossary/Glossary'
import { glossName } from '../glossary/glossName'
import { TagChip } from '../ui/TagChip'

/** A genre or tag chip; MangaBaka's names include loanwords such as Shounen and Isekai. */
export function GlossedChip({
  name,
  label = name,
  options,
  size,
}: {
  name: string
  label?: string
  options: GlossaryOptions | null
  size?: 'sm' | 'md'
}) {
  const glossed = glossName(name, options, label)
  const chip = <TagChip size={size}>{glossed.label}</TagChip>
  return glossed.entries.length > 0 ? <GlossaryTip entries={glossed.entries}>{chip}</GlossaryTip> : chip
}
