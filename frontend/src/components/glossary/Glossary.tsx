import { useEffect, useId, useMemo, useRef, useState, type PointerEvent, type ReactElement, type ReactNode, type Ref } from 'react'
import { Popover } from '@mantine/core'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useLabel } from '../../i18n-context'
import { boldTitles, glossaryEntry, matchSynopsis, type GlossaryOptions } from '../../lib/glossary/match'
import type { GlossaryEntry, GlossaryLanguage } from '../../lib/glossary/terms'
import { useGlossaryOptions } from '../../lib/glossary/useGlossary'
import { glossName, keyboardFocus, underline } from './glossName'

const LANGUAGE: Record<GlossaryLanguage, MessageDescriptor> = {
  ja: msg`Japanese`,
  ko: msg`Korean`,
  zh: msg`Chinese`,
}

/** Words on a card before no related one is added, so a card stays short enough to be read. */
const MAX_WITH_RELATED = 3

/** The hover card: each word with its original script, language and meaning, then its counterpart. */
export function GlossaryCard({
  entries,
  note,
  ref,
}: {
  entries: readonly GlossaryEntry[]
  note?: string | null
  ref?: Ref<HTMLDivElement>
}) {
  const label = useLabel()
  const shown = new Set(entries.map((e) => e.term))
  const pairs: GlossaryEntry[] = []
  for (const entry of entries) {
    const pair = entry.pair ? glossaryEntry(entry.pair) : undefined
    if (pair && !shown.has(pair.term) && shown.size < MAX_WITH_RELATED) {
      shown.add(pair.term)
      pairs.push(pair)
    }
  }

  const block = (entry: GlossaryEntry, related = false) => (
    <div key={entry.term} className="gloss-entry" data-related={related || undefined}>
      <div className="gloss-head">
        <span className="gloss-term">{entry.term}</span>
        {entry.script && (
          <span className="gloss-script" lang={entry.lang === 'zh' ? 'zh-Hans' : (entry.lang ?? undefined)}>
            {entry.script}
          </span>
        )}
        {entry.lang && <span className="gloss-lang">{label(LANGUAGE[entry.lang])}</span>}
      </div>
      <p className="gloss-def">{label(entry.definition)}</p>
    </div>
  )

  return (
    <div className="gloss-card" ref={ref}>
      {note && <p className="gloss-note">{note}</p>}
      {entries.map((e) => block(e))}
      {pairs.map((e) => block(e, true))}
    </div>
  )
}

function useDescription(entries: readonly GlossaryEntry[], note?: string | null) {
  const label = useLabel()
  const meanings = entries.map((e) => `${e.term}: ${label(e.definition)}`)
  return (note ? [note, ...meanings] : meanings).join(' ')
}

const OPEN_DELAY = 250
const CLOSE_DELAY = 150

/**
 * Wraps something that carries glossary words in the hover card. A mouse opens it on hover and it
 * stays open while the pointer is over the word or the card, so a long card can be read at any
 * zoom. A tap, Enter or Space toggles it, keyboard focus opens it, the up and down arrows scroll it,
 * Escape and a click elsewhere close it. Screen readers get the meanings as the element's description.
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
  const description = useDescription(entries, note)
  const descriptionId = useId()
  const [opened, setOpened] = useState(false)
  const timer = useRef<number | undefined>(undefined)
  const pointer = useRef('mouse')
  const card = useRef<HTMLDivElement>(null)
  useEffect(() => () => window.clearTimeout(timer.current), [])

  const later = (open: boolean, delay: number) => {
    window.clearTimeout(timer.current)
    timer.current = window.setTimeout(() => setOpened(open), delay)
  }
  const now = (open: boolean) => {
    window.clearTimeout(timer.current)
    setOpened(open)
  }
  const hover = {
    onPointerEnter: (e: PointerEvent) => {
      if (e.pointerType === 'mouse') later(true, opened ? 0 : OPEN_DELAY)
    },
    onPointerLeave: (e: PointerEvent) => {
      if (e.pointerType === 'mouse') later(false, CLOSE_DELAY)
    },
  }

  return (
    <Popover
      opened={opened}
      onChange={now}
      position="top"
      withArrow
      zIndex={1001}
      returnFocus={false}
      trapFocus={false}
      classNames={{ dropdown: 'gloss-pop' }}
    >
      <Popover.Target>
        <span
          className="gloss-anchor"
          role="button"
          tabIndex={0}
          aria-describedby={descriptionId}
          // Escape closes the card, not a modal around it.
          data-mantine-stop-propagation={opened ? 'true' : undefined}
          {...hover}
          onPointerDown={(e) => {
            pointer.current = e.pointerType
          }}
          onClick={() => now(pointer.current === 'mouse' ? true : !opened)}
          onFocus={(e) => {
            if (keyboardFocus(e)) now(true)
          }}
          onBlur={() => later(false, CLOSE_DELAY)}
          onKeyDown={(e) => {
            if (e.key === 'Escape' && opened) {
              e.preventDefault()
              now(false)
            } else if (e.key === 'Enter' || e.key === ' ') {
              e.preventDefault()
              now(!opened)
            } else if ((e.key === 'ArrowDown' || e.key === 'ArrowUp') && opened) {
              // Focus stays on the word, so the arrows scroll a card too long for the window.
              const el = card.current
              if (!el || el.scrollHeight <= el.clientHeight) return
              e.preventDefault()
              el.scrollBy({ top: e.key === 'ArrowDown' ? 40 : -40 })
            }
          }}
        >
          {children}
          <span id={descriptionId} hidden>
            {description}
          </span>
        </span>
      </Popover.Target>
      <Popover.Dropdown {...hover} maw={340}>
        <GlossaryCard entries={entries} note={note} ref={card} />
      </Popover.Dropdown>
    </Popover>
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
