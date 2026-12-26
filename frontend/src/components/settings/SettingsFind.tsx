import '../../styles/settings-find.css'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Button, UnstyledButton } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { Link } from 'react-router-dom'
import { useLabel } from '../../i18n-context'
import { announce } from '../../lib/announce'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { countSettings, type SettingsMatch } from '../../lib/settingsFind'
import { SettingsFocusContext, type SettingsFocus } from '../../pages/settings/newSettings'
import { SETTINGS_SECTIONS, SETTINGS_TABS, settingsPath, type SettingsEntry, type SettingsTabKey } from '../../pages/settings/registry'
import { SettingsEntrySection } from '../../pages/settings/SettingsEntrySection'
import { openPaletteWith } from '../commandPaletteChunk'
import { Callout } from '../ui/Callout'
import { EmptyState } from '../ui/EmptyState'
import { MetaList } from '../ui/MetaList'
import { MarkedText } from './MarkedText'
import { UnsavedOf } from './SaveButton'
import { announceSettingsTarget, settingAnchor } from './settingsTarget'

const FIRST = 12
/** As long as a card says "Saved" before it goes back among the others. */
const SAVED_MS = 1800
const SAID_AFTER_MS = 500

/** A card that stays although something else is looked for: with what it showed, and what matches now. */
function together(kept: SettingsMatch, now: SettingsMatch | undefined): SettingsMatch {
  if (!now) return { ...kept, by: undefined }
  if (kept.inside.length === 0) return kept
  return { ...kept, inside: [...new Set([...kept.inside, ...now.inside])], whole: kept.whole || now.whole, by: undefined }
}

/** The cards that hold unsaved edits, for as long as they do. They stand above the matches. */
function useKept(matches: SettingsMatch[], query: string, unsaved: readonly string[]) {
  const [last, setLast] = useState<{ query: string; matches: SettingsMatch[]; kept: SettingsMatch[] }>({ query, matches, kept: [] })
  let { kept } = last
  if (last.query !== query) {
    // Only now, with the focus in the search field: a card never moves while someone types in it.
    const shown = [...last.kept, ...last.matches.filter((m) => !last.kept.some((k) => k.card.id === m.card.id))]
    kept = shown
      .filter((m) => unsaved.includes(m.card.id))
      .map((m) => together(m, matches.find((now) => now.card.id === m.card.id)))
    setLast({ query, matches, kept })
  } else if (last.matches !== matches) setLast({ query, matches, kept })

  const done = kept.find((m) => !unsaved.includes(m.card.id))?.card.id
  useEffect(() => {
    if (!done) return
    const release = () => {
      if (document.getElementById(`setting-${done}`)?.contains(document.activeElement)) return
      setLast((now) => ({ ...now, kept: now.kept.filter((m) => m.card.id !== done) }))
    }
    const later = () => {
      window.clearTimeout(timer)
      timer = window.setTimeout(release, 0)
    }
    let timer = window.setTimeout(() => {
      document.addEventListener('focusout', later)
      release()
    }, SAVED_MS)
    return () => {
      window.clearTimeout(timer)
      document.removeEventListener('focusout', later)
    }
  }, [done])

  return kept
}

/** What Find shows in place of the tab: the real cards, each with only the settings that match. */
export function SettingsFind({
  query,
  matches,
  unsaved,
  onOpenTab,
}: {
  query: string
  /** What `findSettings` has for the query. */
  matches: SettingsMatch[]
  /** The cards that hold unsaved edits. */
  unsaved: readonly string[]
  onOpenTab: (tab: SettingsTabKey) => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const kept = useKept(matches, query, unsaved)
  const [all, setAll] = useState<string | null>(null)
  const rest = matches.filter((m) => !kept.some((k) => k.card.id === m.card.id))
  // A card someone types in is never the one that "Show more" hides again.
  const shown = all === query ? rest : rest.filter((m, i) => i < FIRST || unsaved.includes(m.card.id))
  const hidden = rest.length - shown.length
  const tabs = [...new Set(shown.map((m) => m.card.tab))]
  const found = countSettings(matches)

  useEffect(() => {
    if (!query) return
    const said = found === 0 ? t`No setting called “${query}”` : plural(found, { one: '# setting found', other: '# settings found' })
    const timer = window.setTimeout(() => announce(said), SAID_AFTER_MS)
    return () => window.clearTimeout(timer)
  }, [query, found, t])

  const card = (match: SettingsMatch) => (
    <FoundCard key={match.card.id} match={match} query={query} unsaved={unsaved.includes(match.card.id)} />
  )
  // One flat list with keys, so a card that changes its place stays the same card, with all that was typed in it.
  return (
    <div className="settings-find">
      {kept.length > 0 && (
        <h2 key="kept" className="settings-find-head">
          <Trans>Not saved yet</Trans>
        </h2>
      )}
      {[
        ...kept.map(card),
        ...tabs.flatMap((key) => {
          const label = SETTINGS_TABS.find((x) => x.key === key)!.label
          const tabName = renderLabel(label)
          return [
            <div key={`tab-${key}`} className="settings-find-head">
              <h2>{tabName}</h2>
              <UnstyledButton
                className="settings-find-open"
                aria-label={t({ message: `Open tab: ${tabName}`, comment: 'In the search results of Settings: goes to the tab the results below stand on.' })}
                onClick={() => onOpenTab(key)}
              >
                <Trans>Open tab</Trans>
              </UnstyledButton>
            </div>,
            ...shown.filter((m) => m.card.tab === key).map(card),
          ]
        }),
      ]}
      {hidden > 0 && (
        <Button key="more" variant="default" className="settings-find-more" onClick={() => setAll(query)}>
          <Plural value={hidden} one="Show # more" other="Show # more" />
        </Button>
      )}
      {query !== '' && matches.length === 0 && (
        <EmptyState
          key="none"
          compact
          mood="asking"
          title={t`No setting called “${query}”`}
          actionLabel={t`Search everything`}
          onAction={() => openPaletteWith(query)}
        />
      )}
    </div>
  )
}

function FoundCard({ match, query, unsaved }: { match: SettingsMatch; query: string; unsaved: boolean }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { card, inside, whole, by } = match
  // Asked for all of it, and still so while something in it waits.
  const [opened, setOpened] = useState<string | null>(null)
  if (opened !== null && opened !== query) setOpened(unsaved ? query : null)
  const reduced = inside.length > 0 && opened === null
  const ids = inside.map((e) => e.id).join(' ')
  const root = useRef<HTMLDivElement>(null)

  const place = usePlaceName(card)
  const nestedIn = useNestedPlace(card.id)
  const nested = nestedIn ? inside.filter((e) => e.nested) : []
  const goTo = settingsPath(inside[0] ?? card)
  const names = nested.map((e) => renderLabel(e.title)).join(', ')
  const focus = useMemo<SettingsFocus>(
    () => ({
      why: 'find',
      query,
      ids: reduced ? new Set(ids.split(' ')) : null,
      note: (
        <MetaList
          inline
          items={[
            <Link key="home" to={goTo} className="settings-find-home">
              {place}
            </Link>,
            names && <MarkedText key="names" text={names} query={query} />,
            names && nestedIn,
            by && t`Found by “${by}”`,
          ]}
        />
      ),
    }),
    [query, reduced, ids, goTo, place, names, nestedIn, by, t],
  )
  const title = renderLabel(card.title)
  return (
    <div ref={root} id={`setting-${card.id}`} className="settings-entry settings-find-card">
      <div className={reduced ? 'new-setting-focus' : undefined}>
        <SettingsFocusContext value={focus}>
          <UnsavedOf entry={card.id}>
            <SettingsEntrySection entry={card} />
          </UnsavedOf>
        </SettingsFocusContext>
      </div>
      {reduced && whole && (
        <Button
          variant="subtle"
          size="xs"
          className="settings-find-all"
          onClick={() => {
            setOpened(query)
            root.current?.querySelector<HTMLElement>('.panel :is(button, input):not(:disabled)')?.focus({ preventScroll: true })
          }}
        >
          <Trans comment="Below a settings card in the search results that shows only some of its settings.">Show all of {title}</Trans>
        </Button>
      )}
    </div>
  )
}

/** "Library, Names and files": where a card stands when it isn't a search result. */
function usePlaceName(card: SettingsEntry): string {
  const renderLabel = useLabel()
  const tab = SETTINGS_TABS.find((x) => x.key === card.tab)
  const section = SETTINGS_SECTIONS.find((s) => s.id === card.section)
  return [tab, section].map((x) => x && renderLabel('label' in x ? x.label : x.title)).filter(Boolean).join(', ')
}

/** Where in its card a setting stands that isn't on the card itself (`nested`). */
function useNestedPlace(card: string): string | undefined {
  const { t } = useLingui()
  switch (card) {
    case 'reader':
      return t`Inside each profile`
    case 'scrobbling':
      return t`Inside each tracker`
    case 'notification-prefs':
      return t`In the list of events`
    case 'upscaling':
      return t`In the list of models`
  }
}

/** Over a tab that keeps its place because something in it isn't saved: why there are no results yet, and where. */
export function SettingsFindHeld({ visible, unsaved }: { visible: SettingsEntry[]; unsaved: readonly string[] }) {
  const renderLabel = useLabel()
  const goTo = useCallback((id: string) => {
    announceSettingsTarget(id)
    // The page it stands on opens first.
    requestAnimationFrame(() => {
      const el = settingAnchor(id)
      el?.scrollIntoView({ block: 'start', behavior: scrollBehavior() })
      // The first field, not the Back button over it.
      const field = el?.querySelector<HTMLElement>('input, textarea') ?? el?.querySelector<HTMLElement>('button')
      field?.focus({ preventScroll: true })
    })
  }, [])
  const cards = unsaved.map((id) => visible.find((e) => e.id === id)).filter((e) => e !== undefined)
  return (
    <Callout
      tone="warn"
      role="status"
      mb="md"
      actions={cards.map((e) => (
        <Button key={e.id} variant="default" size="xs" onClick={() => goTo(e.id)}>
          {renderLabel(e.title)}
        </Button>
      ))}
    >
      <Trans>Save or discard your changes to see results.</Trans>
    </Callout>
  )
}
