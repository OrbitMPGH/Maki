import '../styles/settings.css'
import '../styles/settings-phone.css'
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { flushSync } from 'react-dom'
import { SettingsShownContext } from '../components/settings/settingsPlace'
import { announceSettingsTarget, forgetSettingsTarget, settingAnchor } from '../components/settings/settingsTarget'
import { Link, useLocation, useNavigate, useSearchParams } from 'react-router-dom'
import { useLingui as useLinguiReact } from '@lingui/react'
import { msg } from '@lingui/core/macro'
import { useLabel } from '../i18n-context'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { ActionIcon, Kbd, Stack, Tabs } from '@mantine/core'
import { PageBar } from '../components/ui/PageBar'
import { PageHeader } from '../components/ui/PageHeader'
import { Menu } from '../components/ui/Menu'
import { OverflowButton } from '../components/ui/OverflowButton'
import { SearchInput } from '../components/ui/SearchInput'
import { Tooltip } from '../components/ui/Tooltip'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { useAuth } from '../auth/AuthProvider'
import {
  SETTINGS_ENTRY_ALIASES,
  SETTINGS_TAB_ALIASES,
  SETTINGS_TABS,
  settingsPath,
  tabParts,
  type SettingsEntry,
} from './settings/registry'
import { NewSettingsContext, SettingsFocusContext, useNewSettingIds } from './settings/newSettings'
import { countSettings, findSettings } from '../lib/settingsFind'
import { IconArrowLeft, IconArrowRight, IconConfetti, IconRoute, IconSearch } from '../lib/icons'
import { useVisibleSettingsEntries } from './settings/useVisibleSettingsEntries'
import { useCompleteSetup } from '../api/hooks'
import { useReaderUsed } from '../api/reader'
import { UnsavedOf, UnsavedSettingsContext } from '../components/settings/SaveButton'
import { SettingsFind, SettingsFindHeld } from '../components/settings/SettingsFind'
import { SettingsPhoneList, cameFromList, type PhoneListTab } from '../components/settings/SettingsPhoneList'
import { useFind } from '../components/settings/useFind'
import { useLeaveGuard, type LeaveTarget } from '../lib/useLeaveGuard'
import { useTabSwitched } from '../lib/useTabSwitch'
import { SettingsIndex, SettingsStrip, centerInStrip, type SettingsPlaceLink } from '../components/settings/SettingsIndex'
import { onPageScroll, pageScrollTop, pageScroller, scrollPageTo } from '../lib/pageScroll'
import { usePhoneWidth } from '../lib/phoneWidth'
import { useShortcutBindings } from '../lib/shortcuts'
import { scrollBehavior } from '../lib/scrollBehavior'
import { ConfirmDialog } from '../components/ui/ConfirmDialog'
import { useTabLayout, useTabReady, useWarmSettingsTabs, warmAllSettingsTabs } from './settings/tabChunks'
import { SettingsEntrySection } from './settings/SettingsEntrySection'
import { escapeIsTaken } from './settings/SettingsGroup'

const NEW_TAB = 'new'
const NEW_TAB_LABEL = msg({ message: 'New', context: 'recently added setting' })

interface NewCard {
  /** The entry the card's link jumps to: the card itself, or its first new control. */
  jumpTo: SettingsEntry
  /** New controls that sit inside an editor or a row of the card, named under its title. */
  nested: SettingsEntry[]
}

/**
 * The cards the New tab shows. A new control inside an older card brings that card along, once,
 * and its link jumps to the control rather than the card's top.
 */
function newSettingCards(visible: SettingsEntry[], newIds: ReadonlySet<string>) {
  const cards = new Map<string, NewCard>()
  for (const entry of visible) {
    if (!newIds.has(entry.id)) continue
    const card = entry.within ? visible.find((e) => e.id === entry.within) : entry
    if (!card) continue
    const found = cards.get(card.id) ?? { jumpTo: entry, nested: [] }
    if (entry.nested) found.nested.push(entry)
    cards.set(card.id, found)
  }
  return cards
}

/**
 * A card on the New tab that is there only for new controls inside it: just those controls, and
 * the names of any that are inside an editor or a row rather than on the card itself.
 */
function NewSettingFocus({ newIds, nested, children }: { newIds: ReadonlySet<string>; nested: SettingsEntry[]; children: ReactNode }) {
  const { i18n } = useLingui()
  const renderLabel = useLabel()
  const names = new Intl.ListFormat(i18n.locale, { type: 'conjunction' }).format(
    nested.map((e) => renderLabel(e.title)),
  )
  const note =
    nested.length > 0 ? (
      <Trans comment="On the New tab of Settings: new settings found inside this card's list or editor.">
        New in here: {names}.
      </Trans>
    ) : undefined
  return (
    <div className="new-setting-focus">
      <SettingsFocusContext value={{ note, ids: newIds, why: 'new' }}>{children}</SettingsFocusContext>
    </div>
  )
}

/** Where a card on the New tab normally lives, as a link that goes there. */
function NewSettingHome({ card, jumpTo }: { card: SettingsEntry; jumpTo: SettingsEntry }) {
  const renderLabel = useLabel()
  const home = SETTINGS_TABS.find((x) => x.key === card.tab)
  if (!home) return null
  const tabName = renderLabel(home.label)
  return (
    <Link to={settingsPath(jumpTo)} className="new-setting-home">
      <Trans comment="On the New tab of Settings: links to the tab where this card normally lives.">In {tabName}</Trans>
      <IconArrowRight size={16} aria-hidden />
    </Link>
  )
}

/** What the page shows besides a tab. No tab has these names. */
const LIST = '(list)'
const FIND = '(find)'

/** The account's own tabs stand first in the list on a phone, the instance's in a panel of their own. */
const OWN_TABS = ['account', 'preferences', 'reading']

export default function SettingsPage() {
  const { t } = useLingui()
  const { _, i18n } = useLinguiReact()
  const renderLabel = useLabel()
  const phone = usePhoneWidth()
  const location = useLocation()
  const navigate = useNavigate()
  const { me } = useAuth()
  const isAdmin = me?.isAdmin ?? false
  const [searchParams, setSearchParams] = useSearchParams()
  const completeSetup = useCompleteSetup()
  const readerUsedPending = useReaderUsed().isPending
  const visible = useVisibleSettingsEntries()
  const newIds = useNewSettingIds(visible)
  const newCards = useMemo(() => newSettingCards(visible, newIds), [visible, newIds])
  const realTabs = useMemo(
    () => SETTINGS_TABS.filter((t) => visible.some((e) => e.tab === t.key)),
    [visible],
  )
  const tabs = useMemo(
    () => (newCards.size > 0 ? [{ key: NEW_TAB, label: NEW_TAB_LABEL }, ...realTabs] : realTabs),
    [newCards, realTabs],
  )
  const fallbackTab = realTabs[0]?.key ?? 'account'

  // The tab lives in the URL rather than in state so a deep link from the command palette lands on
  // the right one, and so the panel holding the target card is mounted by the time the scroll effect
  // below runs. A visible `s` decides the tab on its own, so a link with a stale `tab` still lands.
  const rawTarget = searchParams.get('s')
  const target = rawTarget ? (SETTINGS_ENTRY_ALIASES[rawTarget] ?? rawTarget) : null
  const targetTab = target ? visible.find((e) => e.id === target)?.tab : undefined
  const rawTab = searchParams.get('tab')
  const requested = targetTab ?? (rawTab ? (SETTINGS_TAB_ALIASES[rawTab] ?? rawTab) : null)
  const requestedTab = tabs.some((t) => t.key === requested) ? requested : null
  // Kavita read sync stays hidden until the reader-used answer arrives, so a cold deep link to it
  // waits rather than being consumed while it still resolves to no tab.
  const awaitingTarget = target === 'kavita-sync' && readerUsedPending

  // On a phone an address without a tab is the list of them. A window that gets narrower keeps the tab it shows.
  const [wasPhone, setWasPhone] = useState(phone)
  const [keptTab, setKeptTab] = useState<string | null>(null)
  if (wasPhone !== phone) {
    setWasPhone(phone)
    if (phone && !requestedTab) setKeptTab(fallbackTab)
  }
  if (keptTab && requestedTab) setKeptTab(null)
  const listed = phone && !requestedTab && !keptTab && !awaitingTarget
  const activeTab = requestedTab ?? fallbackTab
  // Whoever changes the address in place keeps what the entry remembers, such as where the tab was opened from.
  const entryState = useRef<unknown>(null)
  entryState.current = location.state
  useEffect(() => {
    if (!keptTab) return
    setSearchParams(
      (current) => {
        current.set('tab', keptTab)
        return current
      },
      { replace: true, state: entryState.current },
    )
  }, [keptTab, setSearchParams])

  const viewOf = (search: string) => {
    const params = new URLSearchParams(search)
    if (params.get('find')?.trim()) return FIND
    const s = params.get('s')
    const sTarget = s ? (SETTINGS_ENTRY_ALIASES[s] ?? s) : null
    const fromTarget = sTarget ? visible.find((e) => e.id === sTarget)?.tab : undefined
    const tabParam = params.get('tab')
    const want = fromTarget ?? (tabParam ? (SETTINGS_TAB_ALIASES[tabParam] ?? tabParam) : null)
    return tabs.some((x) => x.key === want) ? want! : phone ? LIST : fallbackTab
  }
  const tabEntries = useMemo(
    () =>
      activeTab === NEW_TAB
        ? visible.filter((e) => newCards.has(e.id))
        : visible.filter((e) => e.tab === activeTab && !e.within),
    [visible, activeTab, newCards],
  )
  const shown = useMemo(() => new Set(visible.map((e) => e.id)), [visible])
  const Layout = useTabLayout(activeTab)

  // The tab rail scrolls sideways on a phone; the open tab is brought into view, not left off the edge.
  const tabListRef = useRef<HTMLDivElement>(null)
  useEffect(() => {
    centerInStrip(tabListRef.current, tabListRef.current?.querySelector<HTMLElement>('[data-active]'))
  }, [activeTab])

  // Panels unmount on a tab change (`keepMounted={false}`), which used to drop half-typed edits
  // without a word. Cards report through SettingsSection; a switch away from unsaved edits asks first.
  const unsaved = useRef(new Set<string>())
  /** The entries of the cards that do (`UnsavedOf`). */
  const [unsavedCards, setUnsavedCards] = useState<readonly string[]>([])
  const reportUnsaved = useCallback((id: string, dirty: boolean) => {
    if (dirty) unsaved.current.add(id)
    else unsaved.current.delete(id)
    const cards = [...new Set([...unsaved.current].map((each) => each.split('/')[0]))]
    setUnsavedCards((now) => (now.join() === cards.join() ? now : cards))
  }, [])
  const unsavedCount = unsavedCards.length
  const [pendingLeave, setPendingLeave] = useState<(() => void) | null>(null)

  const find = useFind({ place: listed ? LIST : activeTab, linked: target !== null, unsaved: unsavedCount > 0 })
  const matches = useMemo(() => findSettings(visible, find.query, _), [visible, find.query, _, i18n.locale])
  const view = find.open ? FIND : listed ? LIST : activeTab

  const field = useRef<HTMLInputElement>(null)
  /** On a phone a tab has a button for the field, which then stands under the header until it is left empty. */
  const [fieldAsked, setFieldAsked] = useState(false)
  /** How far the page was scrolled before the field was used, to go back there. */
  const before = useRef<number | null>(null)
  const goBackTo = useRef<number | null>(null)
  const finding = find.open
  const rememberTop = useCallback(() => {
    if (!finding) before.current ??= pageScrollTop()
  }, [finding])
  const goToField = useCallback(() => {
    rememberTop()
    // In the same task as the press, or iOS keeps its keyboard down.
    flushSync(() => setFieldAsked(true))
    scrollPageTo(0)
    field.current?.focus({ preventScroll: true })
  }, [rememberTop])
  const stopFinding = () => {
    const top = before.current ?? 0
    before.current = null
    if (find.open) goBackTo.current = top
    else scrollPageTo(top)
    find.close()
    setFieldAsked(false)
    if (phone || top > 0) field.current?.blur()
  }
  const leaveFind = () => {
    if (find.open && unsaved.current.size > 0) setPendingLeave(() => stopFinding)
    else stopFinding()
  }
  const switchTab = (value: string) => {
    if (find.open && !listed && value === activeTab) leaveFind()
    else setSearchParams({ tab: value })
  }

  // "/" goes to the field, unless a field or a window has the keys, or the reader gave the key to the search over everything.
  const slashIsTaken = useShortcutBindings()['app.search'].some((combo) => combo.endsWith('/'))
  useEffect(() => {
    if (slashIsTaken) return
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== '/' || event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey) return
      if (escapeIsTaken(event.target)) return
      event.preventDefault()
      goToField()
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [slashIsTaken, goToField])

  // Where the page stands when it changes between the list, a tab and the results. Between two tabs it stays.
  const listTop = useRef(0)
  const arrow = useRef<HTMLButtonElement>(null)
  const lastView = useRef(view)
  useLayoutEffect(() => {
    const from = lastView.current
    if (from === view) return
    lastView.current = view
    if (goBackTo.current !== null) scrollPageTo(goBackTo.current)
    else if (view === LIST) scrollPageTo(listTop.current)
    else if (from === LIST || from === FIND) scrollPageTo(0)
    goBackTo.current = null
    if (from === FIND || view === FIND) return
    if (from === LIST) arrow.current?.focus({ preventScroll: true })
    else if (view === LIST) document.querySelector<HTMLElement>(`.settings-phone-row[data-tab="${from}"]`)?.focus({ preventScroll: true })
  }, [view])

  // Any navigation that leaves the page or lands on another tab (sidebar, command palette, Back)
  // goes through the same prompt as the tab strip.
  useLeaveGuard(
    (next: LeaveTarget) => {
      if (unsaved.current.size === 0) return false
      if (next.pathname !== window.location.pathname) return true
      return viewOf(next.search) !== view
    },
    (proceed) => setPendingLeave(() => proceed),
  )

  useEffect(() => {
    if (unsavedCount === 0) return
    const warn = (event: BeforeUnloadEvent) => event.preventDefault()
    window.addEventListener('beforeunload', warn)
    return () => window.removeEventListener('beforeunload', warn)
  }, [unsavedCount])

  const pendingFlashCleanup = useRef<(() => void) | null>(null)

  useEffect(
    () => () => {
      pendingFlashCleanup.current?.()
      forgetSettingsTarget()
    },
    [],
  )

  useEffect(() => {
    if (!target || awaitingTarget) return
    pendingFlashCleanup.current?.()
    pendingFlashCleanup.current = null
    // Consumed immediately, so picking the same entry twice in a row flashes it twice. This also
    // re-runs the effect with no target, which is why nothing below is torn down on cleanup: the
    // scroll and the flash have to outlive the render that clears the parameter.
    setSearchParams(
      (current) => {
        const next = new URLSearchParams(current)
        next.delete('s')
        next.delete('find')
        // Pins the tab the target resolved to, which may differ from the link's own `tab`.
        if (!listed) next.set('tab', activeTab)
        return next
      },
      { replace: true, state: entryState.current },
    )
    if (listed) return

    // A control inside an editor or a row has no anchor of its own; its card does.
    const within = visible.find((e) => e.id === target)?.within
    const locate = () => settingAnchor(target, within)
    // Its card opens the page the target is on, so its row is there by the time it is looked up. A card
    // that is drawn only later does so then.
    announceSettingsTarget(target, () => {
      window.setTimeout(() => {
        show()
        triggerFlash()
      }, 0)
    })
    // Cards above the target fill in as their queries resolve (the source table, the indexer list),
    // which pushes it down after the first scroll lands. Re-anchoring twice costs nothing and is
    // what makes a deep link arrive at the card rather than somewhere above it.
    const scrollTo = (el: HTMLElement) => {
      // An opened page or card longer than the window starts at its top.
      const long = el.closest('.settings-group') !== null && el.offsetHeight > window.innerHeight * 0.7
      el.scrollIntoView({ block: long ? 'start' : 'center', behavior: scrollBehavior() })
    }
    const show = () => {
      const el = locate()
      if (el) scrollTo(el)
    }

    let flashed = false
    let flashedEl: HTMLElement | null = null
    let cleanupListeners: (() => void) | null = null
    let removeTimer: number | undefined
    const triggerFlash = () => {
      if (flashed) return
      flashed = true
      cleanupListeners?.()
      cleanupListeners = null
      const el = locate()
      if (!el) return
      flashedEl = el
      el.classList.remove('settings-flash')
      void el.offsetWidth
      el.classList.add('settings-flash')
      removeTimer = window.setTimeout(() => {
        el.classList.remove('settings-flash')
        flashedEl = null
      }, 2200)
    }

    const startTimer = window.setTimeout(() => {
      const el = locate()
      if (!el) return
      const behavior = scrollBehavior()
      scrollTo(el)
      if (behavior === 'auto') {
        triggerFlash()
        return
      }
      // Wait for smooth scrolling to land before flashing, so the highlight doesn't burn out while off-screen.
      const scroller = pageScroller() ?? window
      let scrolled = false
      let settleTimer: number | undefined
      const onScrollEnd = () => triggerFlash()
      const stopScroll = onPageScroll(() => {
        scrolled = true
        window.clearTimeout(settleTimer)
        settleTimer = window.setTimeout(triggerFlash, 180)
      })
      scroller.addEventListener('scrollend', onScrollEnd, { once: true })
      const idleCheck = window.setTimeout(() => {
        if (!scrolled) triggerFlash()
      }, 120)
      const maxFallback = window.setTimeout(triggerFlash, 900)
      cleanupListeners = () => {
        scroller.removeEventListener('scrollend', onScrollEnd)
        stopScroll()
        window.clearTimeout(settleTimer)
        window.clearTimeout(idleCheck)
        window.clearTimeout(maxFallback)
      }
    }, 0)
    const reanchor1 = window.setTimeout(show, 400)
    const reanchor2 = window.setTimeout(show, 1000)

    pendingFlashCleanup.current = () => {
      window.clearTimeout(startTimer)
      window.clearTimeout(reanchor1)
      window.clearTimeout(reanchor2)
      window.clearTimeout(removeTimer)
      flashedEl?.classList.remove('settings-flash')
      flashedEl = null
      cleanupListeners?.()
      cleanupListeners = null
    }
  }, [target, awaitingTarget, listed, activeTab, setSearchParams, visible])

  // The strip and the index name the sections, or the cards of a tab that has none.
  const ready = useTabReady(activeTab)
  const parts = useMemo(() => tabParts(visible, activeTab), [visible, activeTab])
  const inSections = parts.sections.length > 0 && (Layout !== undefined || !ready)
  const places = useMemo<SettingsPlaceLink[]>(
    () =>
      inSections
        ? parts.sections.map((s) => ({ anchor: `section-${s.id}`, section: s.id, label: renderLabel(s.title) }))
        : tabEntries.map((e) => ({ anchor: `setting-${e.id}`, label: renderLabel(e.title) })),
    // `Layout`: what they lead to is only there once it is.
    [inSections, parts, tabEntries, renderLabel, Layout],
  )

  const phoneTabs = (keep: (key: string) => boolean): PhoneListTab[] => {
    const names = new Intl.ListFormat(i18n.locale, { type: 'unit', style: 'short' })
    const about = (titles: SettingsEntry['title'][]) => names.format(titles.slice(0, 3).map(renderLabel))
    return tabs
      .filter((tab) => keep(tab.key))
      .map((tab) => {
        const label = renderLabel(tab.label)
        if (!('icon' in tab)) {
          const found = visible.filter((e) => newIds.has(e.id))
          return { key: tab.key, label, icon: IconConfetti, about: about(found.map((e) => e.title)), count: found.length }
        }
        const { sections, cards } = tabParts(visible, tab.key)
        return { key: tab.key, label, icon: tab.icon, about: about((sections.length > 0 ? sections : cards).map((x) => x.title)) }
      })
  }

  const setupItem = {
    id: 'setup',
    label: t`Setup guide`,
    icon: IconRoute,
    loading: completeSetup.isPending,
    onClick: () => completeSetup.mutate(false),
  }
  const searchField = (
    <SearchInput
      ref={field}
      value={find.typed}
      onChange={(e) => find.type(e.currentTarget.value)}
      onClear={leaveFind}
      onFocus={() => {
        rememberTop()
        void warmAllSettingsTabs()
      }}
      onBlur={() => {
        if (find.typed) return
        before.current = null
        setFieldAsked(false)
      }}
      onKeyDown={(e) => {
        if (e.nativeEvent.isComposing) return
        if (e.key === 'Escape') {
          e.preventDefault()
          leaveFind()
        } else if (e.key === 'Enter' && phone) e.currentTarget.blur()
      }}
      aria-label={t`Find a setting`}
      aria-keyshortcuts={slashIsTaken ? undefined : '/'}
      placeholder={t`Find a setting`}
      count={find.open && find.query ? countSettings(matches) : undefined}
      rightSectionWidth={find.open && find.query ? 64 : undefined}
      idleSection={phone || slashIsTaken ? undefined : <Kbd size="xs">/</Kbd>}
      className="settings-find-field"
    />
  )
  const openField = (
    <Tooltip label={t`Find a setting`}>
      <ActionIcon variant="default" size={phone ? 'input-sm' : 30} aria-label={t`Find a setting`} onClick={goToField}>
        <IconSearch size={phone ? 18 : 16} />
      </ActionIcon>
    </Tooltip>
  )
  const back = phone && view !== LIST
  const title = back && !find.open ? renderLabel(tabs.find((tab) => tab.key === activeTab)?.label ?? NEW_TAB_LABEL) : t`Settings`
  const fieldUnder = phone && (listed || find.open || fieldAsked || find.typed !== '')
  const countOn = (tab: string) =>
    tab === NEW_TAB ? 0 : countSettings(matches.filter((m) => m.card.tab === tab))

  const tabSwitched = useTabSwitched(view)
  useWarmSettingsTabs()

  return (
    <SurfaceFrame width="narrow" pageStyle="operational" className="settings-surface" data-page-bar="wide">
      <PageBar
        title={title}
        tabs={tabs.map((tab) => {
          const count = find.open ? countOn(tab.key) : 0
          return { value: tab.key, label: renderLabel(tab.label), count: count || undefined, quiet: find.open && !count }
        })}
        value={find.open ? '' : activeTab}
        onChange={switchTab}
        actions={openField}
        watch={tabListRef}
      />
      <div className="settings-head" data-back={back || undefined}>
        {back && (
          <ActionIcon
            ref={arrow}
            variant="subtle"
            color="var(--neutral)"
            size={44}
            aria-label={t`Back`}
            className="settings-head-back"
            onClick={() => {
              if (find.open) leaveFind()
              else if (cameFromList(location.state)) navigate(-1)
              else navigate('/settings', { replace: true })
            }}
          >
            <IconArrowLeft size={20} />
          </ActionIcon>
        )}
        <PageHeader
          compact
          title={title}
          items={listed && !find.open && isAdmin ? [setupItem] : undefined}
          actions={
            phone ? (
              back && !fieldUnder && openField
            ) : (
              <>
                {searchField}
                {isAdmin && (
                  <Menu position="bottom-end" withinPortal>
                    <Menu.Target>
                      <OverflowButton variant="default" size="input-sm" />
                    </Menu.Target>
                    <Menu.Dropdown>
                      <Menu.Item leftSection={<IconRoute size={16} />} disabled={setupItem.loading} onClick={setupItem.onClick}>
                        {setupItem.label}
                      </Menu.Item>
                    </Menu.Dropdown>
                  </Menu>
                )}
              </>
            )
          }
        />
      </div>
      {fieldUnder && searchField}
      <Tabs
        value={find.open || listed ? null : activeTab}
        variant="unstyled"
        className="tab-stage"
        data-tab-switched={tabSwitched || undefined}
        classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
        onChange={(value) => {
          if (value && value !== (find.open ? null : activeTab)) switchTab(value)
        }}
        keepMounted={false}
      >
        <Tabs.List ref={tabListRef}>
          {tabs.map((tab) => {
            const count = find.open ? countOn(tab.key) : 0
            return (
              <Tabs.Tab key={tab.key} value={tab.key} data-quiet={(find.open && !count) || undefined}>
                {renderLabel(tab.label)}
                {count > 0 && <span className="series-tab-count">{count}</span>}
              </Tabs.Tab>
            )
          })}
        </Tabs.List>

        {find.held && <SettingsFindHeld visible={visible} unsaved={unsavedCards} />}
        {view === LIST && (
          <SettingsPhoneList
            groups={[
              phoneTabs((key) => key === NEW_TAB),
              phoneTabs((key) => OWN_TABS.includes(key)),
              phoneTabs((key) => key !== NEW_TAB && !OWN_TABS.includes(key)),
            ]}
            onOpen={() => {
              listTop.current = pageScrollTop()
            }}
          />
        )}
        <UnsavedSettingsContext value={reportUnsaved}>
          <NewSettingsContext value={newIds}>
            {find.open && (
              <div className="settings-layout">
                <SettingsFind query={find.query} matches={matches} unsaved={unsavedCards} onOpenTab={switchTab} />
              </div>
            )}
            {tabs.map((tab) => (
              // On a phone there are no tabs to see: it is a part of the page with the name of its tab.
              <Tabs.Panel key={tab.key} value={tab.key} {...(phone && { role: 'region' })}>
                <div className="settings-layout">
                  <SettingsStrip places={places} />
                  <Stack className="settings-content" gap="xl">
                    {Layout && tab.key === activeTab ? (
                      <SettingsShownContext value={shown}>
                        <Layout shown={shown} />
                      </SettingsShownContext>
                    ) : (
                      tabEntries.map((entry) => (
                        <div key={entry.id} id={`setting-${entry.id}`} className="settings-entry">
                          {tab.key === NEW_TAB && <NewSettingHome card={entry} jumpTo={newCards.get(entry.id)?.jumpTo ?? entry} />}
                          <UnsavedOf entry={entry.id}>
                            {tab.key === NEW_TAB && !newIds.has(entry.id) ? (
                              <NewSettingFocus newIds={newIds} nested={newCards.get(entry.id)?.nested ?? []}>
                                <SettingsEntrySection entry={entry} />
                              </NewSettingFocus>
                            ) : (
                              <SettingsEntrySection entry={entry} />
                            )}
                          </UnsavedOf>
                        </div>
                      ))
                    )}
                  </Stack>
                  <SettingsIndex places={places} />
                </div>
              </Tabs.Panel>
            ))}
          </NewSettingsContext>
        </UnsavedSettingsContext>
      </Tabs>

      <ConfirmDialog
        opened={pendingLeave !== null}
        onClose={() => setPendingLeave(null)}
        title={t`Discard unsaved changes?`}
        description={
          <Plural
            value={unsavedCount}
            one="A card on this page has changes that are not saved. Leaving drops them."
            other="# cards on this page have changes that are not saved. Leaving drops them."
          />
        }
        confirmLabel={<Trans>Discard changes</Trans>}
        cancelLabel={<Trans>Keep editing</Trans>}
        onConfirm={() => {
          const proceed = pendingLeave
          setPendingLeave(null)
          proceed?.()
        }}
      />
    </SurfaceFrame>
  )
}
