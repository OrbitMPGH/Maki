import { useEffect, useId, useMemo, useRef, useState, type PointerEvent, type ReactElement } from 'react'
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
const OPEN_DELAY = 250
const CLOSE_DELAY = 150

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
        {entry.script && <span className="gloss-script" lang={entry.lang === 'zh' ? 'zh-Hans' : entry.lang}>{entry.script}</span>}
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

export function GlossaryTip({ entries, note, children }: { entries: readonly GlossaryEntry[]; note?: string | null; children: ReactElement }) {
  const label = useLabel()
  const meanings = entries.map((e) => `${e.term}: ${label(e.definition)}`)
  const description = (note ? [note, ...meanings] : meanings).join(' ')
  const descriptionId = useId()
  const [opened, setOpened] = useState(false)
  const timer = useRef<number | undefined>(undefined)
  const pointer = useRef('mouse')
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
    onPointerEnter: (e: PointerEvent) => { if (e.pointerType === 'mouse') later(true, opened ? 0 : OPEN_DELAY) },
    onPointerLeave: (e: PointerEvent) => { if (e.pointerType === 'mouse') later(false, CLOSE_DELAY) },
  }

  return (
    <Popover opened={opened} onChange={now} position="top" withArrow zIndex={1001} returnFocus={false} trapFocus={false} classNames={{ dropdown: 'gloss-pop' }}>
      <Popover.Target>
        <span
          className="gloss-anchor"
          role="button"
          tabIndex={0}
          aria-describedby={descriptionId}
          data-mantine-stop-propagation={opened ? 'true' : undefined}
          {...hover}
          onPointerDown={(e) => { pointer.current = e.pointerType }}
          onClick={() => now(pointer.current === 'mouse' ? true : !opened)}
          onFocus={(e) => { if (keyboardFocus(e)) now(true) }}
          onBlur={() => later(false, CLOSE_DELAY)}
          onKeyDown={(e) => {
            if (e.key === 'Escape' && opened) {
              e.preventDefault()
              now(false)
            } else if (e.key === 'Enter' || e.key === ' ') {
              e.preventDefault()
              now(!opened)
            }
          }}
        >
          {children}
          <span id={descriptionId} hidden>{description}</span>
        </span>
      </Popover.Target>
      <Popover.Dropdown {...hover} maw={340}>
        <GlossaryCard entries={entries} note={note} />
      </Popover.Dropdown>
    </Popover>
  )
}

export function GlossedChip({ name, options }: { name: string; options: GlossaryOptions | null }) {
  const { entries, label } = glossName(name, options)
  const chip = <span className="tag-chip"><i className="tag-dot" /><span>{label}</span></span>
  return entries.length > 0 ? <GlossaryTip entries={entries}>{chip}</GlossaryTip> : chip
}

export function GlossaryText({ text, tags, raw }: { text: string; tags: readonly string[]; raw?: string | null }) {
  const options = useGlossaryOptions()
  const tagKey = tags.join('\u0001')
  const matches = useMemo(
    () => (options ? matchSynopsis(text, { tags: tagKey ? tagKey.split('\u0001') : [], titles: boldTitles(raw) }, options) : []),
    [options, text, tagKey, raw],
  )
  return (
    <>
      {underline(text, matches, (word, m) => (
        <GlossaryTip entries={[m.entry]}><span className="gloss-word">{word}</span></GlossaryTip>
      ))}
    </>
  )
}
