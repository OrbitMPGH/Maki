import { useMemo, type ReactElement, type ReactNode } from 'react'
import { Tooltip } from '@mantine/core'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useLabel } from '../../i18n-context'
import { boldTitles, glossaryEntry, matchSynopsis, type GlossaryOptions } from '../../lib/glossary/match'
import type { GlossaryEntry, GlossaryLanguage } from '../../lib/glossary/terms'
import { useGlossaryOptions } from '../../lib/glossary/useGlossary'
import { glossName, underline } from './glossName'

const LANGUAGE: Record<GlossaryLanguage, MessageDescriptor> = {
  ja: msg`Japanese`,
  ko: msg`Korean`,
  zh: msg`Chinese`,
}

const TIP_EVENTS = { hover: true, focus: true, touch: true }

/** The hover card: each word with its original script, language and meaning, then its counterpart. */
export function GlossaryCard({ entries, note }: { entries: readonly GlossaryEntry[]; note?: string | null }) {
  const label = useLabel()
  const shown = new Set(entries.map((e) => e.term))
  const pairs: GlossaryEntry[] = []
  for (const entry of entries) {
    const pair = entry.pair ? glossaryEntry(entry.pair) : undefined
    if (pair && !shown.has(pair.term)) {
      shown.add(pair.term)
      pairs.push(pair)
    }
  }

  const block = (entry: GlossaryEntry, related = false) => (
    <div key={entry.term} className="gloss-entry" data-related={related || undefined}>
      <div className="gloss-head">
        <span className="gloss-term">{entry.term}</span>
        {entry.script && (
          <span className="gloss-script" lang={entry.lang === 'zh' ? 'zh-Hans' : entry.lang}>
            {entry.script}
          </span>
        )}
        <span className="gloss-lang">{label(LANGUAGE[entry.lang])}</span>
      </div>
      <p className="gloss-def">{label(entry.definition)}</p>
    </div>
  )

  return (
    <div className="gloss-card">
      {note && <p className="gloss-note">{note}</p>}
      {entries.map((e) => block(e))}
      {pairs.map((e) => block(e, true))}
    </div>
  )
}

function useDescription(entries: readonly GlossaryEntry[]) {
  const label = useLabel()
  return entries.map((e) => `${e.term}: ${label(e.definition)}`).join(' ')
}

/**
 * Wraps something that carries glossary words in the hover card. Touch opens it with a tap and the
 * keyboard on focus; screen readers get the meanings as the element's description.
 */
export function GlossaryTip({
  entries,
  note,
  children,
}: {
  entries: readonly GlossaryEntry[]
  /** Other text for the same card, such as MangaBaka's own description of a tag. */
  note?: string | null
  children: ReactElement
}) {
  const description = useDescription(entries)
  return (
    <Tooltip
      label={<GlossaryCard entries={entries} note={note} />}
      events={TIP_EVENTS}
      withArrow
      multiline
      maw={340}
      openDelay={250}
      zIndex={1001}
    >
      <span className="gloss-anchor" tabIndex={0} aria-description={description}>
        {children}
      </span>
    </Tooltip>
  )
}

/** A plain `.tag-chip` for a tag or genre name, with the hover card when the name has glossary words. */
export function GlossedChip({ name, options }: { name: string; options: GlossaryOptions | null }) {
  const glossed = glossName(name, options)
  const chip = (
    <span className="tag-chip">
      <i className="tag-dot" />
      <span>{glossed.label}</span>
    </span>
  )
  return glossed.entries.length > 0 ? <GlossaryTip entries={glossed.entries}>{chip}</GlossaryTip> : chip
}

/** A synopsis with each glossary word underlined at its first use, each with its own hover card. */
export function GlossaryText({ text, tags, raw }: { text: string; tags: readonly string[]; raw?: string | null }) {
  const options = useGlossaryOptions()
  const tagKey = tags.join('\u0001')
  const matches = useMemo(
    () => (options ? matchSynopsis(text, { tags: tagKey ? tagKey.split('\u0001') : [], titles: boldTitles(raw) }, options) : []),
    [options, text, tagKey, raw],
  )
  return <>{underline(text, matches, (word, m) => <GlossaryWord entry={m.entry}>{word}</GlossaryWord>)}</>
}

function GlossaryWord({ entry, children }: { entry: GlossaryEntry; children: ReactNode }) {
  return (
    <GlossaryTip entries={[entry]}>
      <span className="gloss-word">{children}</span>
    </GlossaryTip>
  )
}
