import { ActionIcon, AppShell, Box, Burger, Group, Stack, Text } from '@mantine/core'
import { useDisclosure, useMediaQuery } from '@mantine/hooks'
import {
  IconArrowLeft,
  IconLayoutSidebarLeftCollapse,
  IconLayoutSidebarLeftExpand,
} from './lib/icons'
import { Suspense, useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { Link, Navigate, Route, Routes, useLocation, useNavigate } from 'react-router-dom'
import {
  useAnnouncements,
  useMetadataSettings,
  useSetupStatus,
  useUiSettings,
} from './api/hooks'
import { usePrefetchRoutesDataOnHover } from './api/bundles'
import { usePendingRequestCount } from './api/requests'
import { useLiveEvents } from './api/signalr'
import { AuthProvider, useAuth } from './auth/AuthProvider'
import { OfflineBanner } from './components/OfflineBanner'
import { OfflineSync } from './pwa/OfflineSync'
import { CommandPaletteTrigger } from './components/CommandPaletteTrigger'
import { loadCommandPalette, onPaletteAsked } from './components/commandPaletteChunk'
import { LazyBoundary, LazyOverlay } from './components/LazyOverlay'
import { retryableLazy } from './lib/retryableLazy'
import { IconBrandMark } from './components/IconBrandMark'
import { NeedsYouPill } from './components/needsYou/NeedsYouPill'
import { useNeedsYouSummary } from './api/needsYou'
import { NotificationBell } from './components/NotificationBell'
import { ActivityButton } from './components/ActivityButton'
import MetadataDumpProgress from './components/MetadataDumpProgress'
import SidebarFooter from './components/layout/SidebarFooter'
import { LastChapterStrip } from './components/layout/LastChapterStrip'
import { PhoneBar } from './components/layout/PhoneBar'
import type { NavBadges } from './components/layout/PhoneMenu'
import { UserMenu } from './components/UserMenu'
import { NavHistoryProvider, ScrollMemory } from './lib/navHistory'
import { TipLayer } from './components/ui/TipLayer'
import { CardMenuHost } from './components/discover/CardMenuHost'
import { EmptyState } from './components/ui/EmptyState'
import { DelayedLoader } from './components/ui/DelayedLoader'
import { RouteErrorBoundary } from './components/RouteErrorBoundary'
import { useLanguageSync } from './i18n-context'
import { ensureCatalogGroup } from './i18n'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { useLingui as useLinguiReact } from '@lingui/react'
import { navSections, isActive, isInSection, READING_PATHS, type NavItem } from './nav'
import { DocumentTitle, DocumentTitleProvider, usePageName } from './lib/documentTitle'
import { useNavMark } from './lib/navMark'
import { lazyRoute, preloadRouteAsync, preloadRoutes, preloadRoutesOnIntent, whenIdle } from './lib/routePreload'
import { SoFarSyncAskDialog } from './components/SoFarSyncAskDialog'
import { KeptPages } from './components/layout/KeptPages'
import { CardProgressSync } from './components/CardProgressSync'
import { useFullWidthSeriesPage } from './lib/seriesPageWidth'
import { readRememberedStartPageTarget, rememberStartPageTarget, resolveStartPageTarget } from './lib/startPage'
import { pageTopEdge } from './lib/pageEdges'
import { usePhoneWidth } from './lib/phoneWidth'
import { pageScroller } from './lib/pageScroll'
import { reduceMotion } from './lib/a11yPrefs'
import { DUR, EASE_CSS, EASE_MOVE_CSS, pacedMs } from './lib/motion'
import { useShortcut } from './lib/shortcuts'
import { Tooltip } from './components/ui/Tooltip'

// Everything else is reached by a navigation, so it can arrive as its own chunk instead of riding
// in the initial bundle. Stats, Settings and Discover are large pages that someone landing on Home
// does not need up front.
// Each chunk loads when a link to it is hovered, focused or touched; the series page and the reader,
// opened from covers all over the app and often by script, also load once the app is idle.
const loadHomePage = () =>
  Promise.all([import('./pages/HomePage'), import('./styles/home.css'), import('./styles/hero-views.css')]).then(([m]) => m)
const HomePage = lazyRoute(loadHomePage, '/home')
if (typeof window !== 'undefined') {
  const startTarget =
    window.location.pathname === '/' ? (readRememberedStartPageTarget() ?? '/home') : window.location.pathname
  if (startTarget === '/home' || startTarget === '/home/') {
    // Through the route, so the page waits for this same load. A second call of its own would not wait
    // for the stylesheets, which the bundler takes for loaded once they have been asked for.
    void preloadRouteAsync('/home')
  }
}
const LibraryPage = lazyRoute(
  () => Promise.all([import('./pages/LibraryPage'), import('./styles/library.css')]).then(([m]) => m),
  '/library',
)
const LoginPage = retryableLazy(() =>
  Promise.all([import('./pages/LoginPage'), ensureCatalogGroup('setup').catch(() => {})]).then(([m]) => ({
    default: m.LoginPage,
  })),
)
const OfflineStartPage = retryableLazy(() =>
  Promise.all([import('./auth/OfflineStartPage'), ensureCatalogGroup('setup').catch(() => {})]).then(([m]) => ({
    default: m.OfflineStartPage,
  })),
)
const SetupAccountPage = retryableLazy(() =>
  Promise.all([import('./pages/SetupAccountPage'), ensureCatalogGroup('setup').catch(() => {})]).then(([m]) => ({
    default: m.SetupAccountPage,
  })),
)
const MetadataGatePage = retryableLazy(() =>
  Promise.all([import('./pages/MetadataGatePage'), ensureCatalogGroup('setup').catch(() => {})]).then(([m]) => m),
)
const LanguageAnnouncementModal = retryableLazy(() => import('./components/LanguageAnnouncementModal'))
const AppearanceAnnouncementModal = retryableLazy(() => import('./components/AppearanceAnnouncementModal'))
const SourceDiscoveryAnnouncementModal = retryableLazy(() => import('./components/SourceDiscoveryAnnouncementModal'))

const SeriesDetailPage = lazyRoute(
  () =>
    Promise.all([
      import('./pages/series/SeriesDetailPage'),
      import('./styles/series.css'),
      import('./styles/hero-views.css'),
      import('./styles/series-phone.css'),
      ensureCatalogGroup('series').catch(() => {}),
      ensureCatalogGroup('glossary').catch(() => {}),
      ensureCatalogGroup('ops').catch(() => {}),
    ]).then(([m]) => m),
  '/series/',
  { idle: true },
)
const AddSeriesPage = lazyRoute(
  () => Promise.all([import('./pages/AddSeriesPage'), ensureCatalogGroup('glossary').catch(() => {})]).then(([m]) => m),
  '/add',
)
const CreatorPage = lazyRoute(
  () => Promise.all([import('./pages/CreatorPage'), ensureCatalogGroup('glossary').catch(() => {})]).then(([m]) => m),
  '/creator/',
)
const ActivityPage = lazyRoute(
  () =>
    Promise.all([
      import('./pages/activity/ActivityPage'),
      import('./styles/activity.css'),
      ensureCatalogGroup('activity').catch(() => {}),
    ]).then(([m]) => m),
  '/activity',
  { idle: 'later' },
)
const RequestsPage = lazyRoute(() => import('./pages/requests/RequestsPage'), '/requests')
const DiscoverPage = lazyRoute(
  () =>
    Promise.all([
      import('./pages/discover/DiscoverPage'),
      ensureCatalogGroup('discover'),
      ensureCatalogGroup('glossary'),
    ]).then(([m]) => m),
  '/discover',
  { idle: true },
)
const ImportPage = lazyRoute(
  () => Promise.all([import('./pages/ImportPage'), ensureCatalogGroup('ops')]).then(([m]) => m),
  '/import',
)
const ScrobblePage = lazyRoute(
  () => Promise.all([import('./pages/ScrobblePage'), import('./styles/scrobble.css'), ensureCatalogGroup('ops')]).then(([m]) => m),
  '/scrobble',
)
const StatsPage = lazyRoute(
  () => Promise.all([import('./pages/StatsPage'), ensureCatalogGroup('stats')]).then(([m]) => m),
  '/stats',
  { idle: 'later' },
)
const NotificationsPage = lazyRoute(() => import('./pages/NotificationsPage'), '/notifications')
const SettingsPage = lazyRoute(
  () =>
    Promise.all([
      import('./pages/SettingsPage'),
      ensureCatalogGroup('settings'),
      import('./pages/settings/tabChunks').then((m) => m.settingsTabReady()),
    ]).then(([m]) => m),
  '/settings',
  { idle: 'later' },
)
const HealthPage = lazyRoute(
  () => Promise.all([import('./pages/health/HealthPage'), ensureCatalogGroup('health')]).then(([m]) => m),
  '/health',
  { idle: 'later' },
)
const PageConversionWizardPage = lazyRoute(
  () =>
    Promise.all([import('./pages/PageConversionWizardPage'), ensureCatalogGroup('settings')]).then(([m]) => m),
  '/settings/page-conversion',
)
const ReaderPage = lazyRoute(
  () =>
    Promise.all([
      import('./pages/reader/ReaderPage'),
      ensureCatalogGroup('reader').catch(() => {}),
    ]).then(([m]) => m),
  '/read/',
  { idle: true },
)

const CommandPaletteModal = retryableLazy(() => loadCommandPalette().then((m) => ({ default: m.CommandPaletteModal })))
const SetupWizard = retryableLazy(() =>
  Promise.all([
    import('./components/SetupWizard'),
    ensureCatalogGroup('settings').catch(() => {}),
    ensureCatalogGroup('setup').catch(() => {}),
  ]).then(([m]) => m),
)

const NAV_COLLAPSED_KEY = 'sidebar-collapsed'

/** The user's own choice, or null when they never toggled it and the window width decides. */
function readNavChoice(): boolean | null {
  try {
    const stored = localStorage.getItem(NAV_COLLAPSED_KEY)
    return stored === '1' ? true : stored === '0' ? false : null
  } catch {
    return null
  }
}

function NotFoundPage() {
  const { t } = useLingui()
  return (
    <EmptyState
      art="missing"
      headingOrder={1}
      title={t`Page not found`}
      actionLabel={t`Go to start page`}
      actionTo="/"
      actionIcon={<IconArrowLeft size={16} />}
    />
  )
}

/** Shared placeholder while a route chunk is in flight. Matches StartPageRedirect's loader. */
function RouteFallback() {
  return <DelayedLoader />
}

/** Whether a vertical scroller has more below, so a low window's drawer can fade its foot instead of
 *  cutting Settings off with nothing to say the list goes on. */
function useScrollMore() {
  const viewportRef = useRef<HTMLDivElement>(null)
  const [more, setMore] = useState(false)
  const update = useCallback(() => {
    const el = viewportRef.current
    if (el) setMore(el.scrollHeight - el.clientHeight - el.scrollTop > 4)
  }, [])
  useEffect(() => {
    const el = viewportRef.current
    if (!el || typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(update)
    observer.observe(el)
    if (el.firstElementChild) observer.observe(el.firstElementChild)
    return () => observer.disconnect()
  }, [update])
  return { viewportRef, more, update }
}

function NavLinks({
  sections,
  onNavigate,
  badges,
}: {
  sections: ReturnType<typeof navSections>
  onNavigate?: () => void
  badges?: NavBadges
}) {
  const { pathname } = useLocation()
  const { _ } = useLinguiReact()
  const { list, mark } = useNavMark(pathname, sections.flatMap((s) => s.items.map((item) => item.path)).join())
  return (
    <Stack gap={22} className="nav-sections" ref={list}>
      <span className="nav-mark" ref={mark} aria-hidden />
      {sections.map((section) => (
        <Stack key={section.label.id} gap={2}>
          <Text className="nav-section-label" mb={2}>
            {_(section.label)}
          </Text>
          {section.items.map((item) => {
            const count = badges?.[item.path]?.count ?? 0
            const tone = badges?.[item.path]?.tone
            const current = isActive(item, pathname)
            const active = isInSection(item, pathname)
            return (
              <Link
                key={item.path}
                to={item.path}
                className="nav-link"
                data-active={active}
                aria-current={current ? 'page' : active ? 'true' : undefined}
                onClick={onNavigate}
              >
                <item.icon size={18} className="nav-icon" />
                {_(item.label)}
                {count > 0 && (
                  <span className="nav-count" data-tone={tone}>
                    {count > 99 ? '99+' : count}
                  </span>
                )}
              </Link>
            )
          })}
        </Stack>
      ))}
    </Stack>
  )
}

function App() {
  return (
    <AuthProvider>
      {/* Outside AuthGate so the stack is recorded on every route, the reader included: it is a
          page you can reach a series from, so it is a page a series has to be able to go back to. */}
      <NavHistoryProvider>
        <ScrollMemory />
        <AuthGate />
        {/* Above the reader/shell split, so the sign-in page and the reader get the same tips. */}
        <TipLayer />
        <CardMenuHost />
      </NavHistoryProvider>
    </AuthProvider>
  )
}

/**
 * Decides between first-run setup, the login screen, and the app.
 *
 * Everything below this point can assume a signed-in user, which is why no page has to handle a
 * missing identity. The server does not rely on that for a moment (every endpoint authorizes
 * independently), but it keeps the UI from rendering half a library while a 401 resolves.
 */
function AuthGate() {
  const location = useLocation()
  const { me, loading, setupNeeded, offline } = useAuth()

  if (loading) {
    return <RouteFallback />
  }

  if (setupNeeded) {
    return (
      <Suspense fallback={<RouteFallback />}>
        <SetupAccountPage />
      </Suspense>
    )
  }

  if (!me) {
    return (
      <Suspense fallback={<RouteFallback />}>
        {offline ? <OfflineStartPage /> : <LoginPage />}
      </Suspense>
    )
  }

  // The reader owns the whole viewport, so it renders outside the AppShell rather than inside
  // <AppShell.Main>. Kept out of NAV_SECTIONS too, which also keeps it out of the ⌘K palette.
  const inReader = location.pathname.startsWith('/read/')

  // Mounted above the reader/shell split so entering the reader neither drops the live
  // subscriptions nor leaves it without inbox toasts and cache updates.
  return (
    // Anew for another account: one that signed in from another tab takes over without the sign-in page in between.
    <DocumentTitleProvider key={me.id}>
      <LiveEvents />
      <ChapterWarmUp />
      <OfflineSync />
      <SoFarSyncAskDialog />
      <DocumentTitle />
      <MetadataGate>
        {inReader ? (
          <RouteErrorBoundary>
            <Suspense fallback={<RouteFallback />}>
              <Routes>
                <Route path="/read/:chapterId" element={<ReaderPage />} />
              </Routes>
            </Suspense>
          </RouteErrorBoundary>
        ) : (
          <AppShellRoutes />
        )}
      </MetadataGate>
    </DocumentTitleProvider>
  )
}

/** What an admin can still open while the dump is missing: enough to find out why and fix it. */
function openToAdminsWithoutDump(pathname: string) {
  return ['/settings', '/health'].some((p) => pathname === p || pathname.startsWith(`${p}/`))
}

/**
 * Holds the app back until the local MangaBaka database is installed, since nothing falls back to
 * the API any more. The reader stays open to everyone, since chapters on disk need no metadata, and
 * Settings and Health stay open to admins. Everything else, "/" included, lands on the gate page
 * rather than redirecting, so StartPageRedirect cannot loop. An admin still in the setup guide is
 * let through: the guide owns the screen, shows the download, and its Finish waits for it. A failed
 * or loading query lets the app through like the other shell flags do, so an offline start still
 * reaches saved chapters.
 */
function MetadataGate({ children }: { children: ReactNode }) {
  const { pathname } = useLocation()
  const { can } = useAuth()
  const isAdmin = can('Admin')
  const { data: metadata } = useMetadataSettings()
  const { data: setup } = useSetupStatus()

  if (metadata?.dumpPresent !== false) return children
  if (pathname.startsWith('/read/')) return children
  if (isAdmin && setup === undefined) return <RouteFallback />
  if (isAdmin && (!setup?.completed || openToAdminsWithoutDump(pathname))) return children
  return (
    <Suspense fallback={<RouteFallback />}>
      <MetadataGatePage />
    </Suspense>
  )
}

function LiveEvents() {
  useLiveEvents()
  return null
}

/** Starts loading a chapter as its Read button is pointed at, in the reader's own chapter list too. */
function ChapterWarmUp() {
  useEffect(() => {
    let stop = () => {}
    let left = false
    const cancel = whenIdle(() => {
      import('./lib/warmRead').then(
        ({ warmReadOnIntent }) => {
          if (!left) stop = warmReadOnIntent()
        },
        () => {},
      )
    })
    return () => {
      left = true
      cancel()
      stop()
    }
  }, [])
  return null
}

// True once the page's own heading has scrolled up under the top bar (or the page has none), so
// the bar names the page only when the big title is out of sight rather than saying it twice.
function usePageTitleAway(active: boolean, pathname: string) {
  const [away, setAway] = useState(false)
  useEffect(() => {
    if (!active) return
    setAway(false)
    let observer: IntersectionObserver | null = null
    const attach = () => {
      // The first one drawn: a kept page (KeptPages) holds its hidden heading ahead of this page's.
      const heading = [...document.querySelectorAll('main h1')].find((h) => h.getClientRects().length > 0)
      if (!heading) {
        setAway(true)
        return
      }
      const edge = pageTopEdge(heading)
      if (typeof IntersectionObserver === 'undefined') {
        setAway(heading.getBoundingClientRect().bottom < edge)
        return
      }
      observer = new IntersectionObserver(
        (entries) => {
          const entry = entries[entries.length - 1]
          if (entry) setAway(!entry.isIntersecting)
        },
        { root: pageScroller(), rootMargin: `${-Math.round(edge)}px 0px 0px 0px`, threshold: 0 },
      )
      observer.observe(heading)
    }
    // A lazy route renders its heading a moment after the path changes; checking at once would
    // flash the name in before the heading exists.
    const settle = window.setTimeout(attach, 400)
    return () => {
      window.clearTimeout(settle)
      observer?.disconnect()
    }
  }, [active, pathname])
  return away
}

function AppShellRoutes() {
  const location = useLocation()
  const navigate = useNavigate()
  const heroPage = /^\/series\/\d+(?:\/|$)/.test(location.pathname)
  const [fullWidthSeriesPage] = useFullWidthSeriesPage()
  usePrefetchRoutesDataOnHover()
  useEffect(() => preloadRoutes(), [])
  useEffect(() => preloadRoutesOnIntent(), [])
  const phone = usePhoneWidth()
  const [pinned, { open: openPinned, close: closePinned }] = useDisclosure()
  // A mouse resting on the burger opens the drawer without pinning it, and leaving the burger and
  // the drawer closes it again. Touch and keyboard never peek: a tap fires pointerenter too, and
  // would open the drawer only for the click that follows to close it.
  const [peeking, setPeeking] = useState(false)
  const peekTimer = useRef(0)
  // How the drawer last opened, which picks its transition: a peek fades in where it stands, a
  // press slides the whole drawer in.
  const [reveal, setReveal] = useState<'hover' | 'press'>('press')
  // A window made phone-narrow has no drawer left to be open.
  const opened = !phone && (pinned || peeking)
  const close = () => {
    window.clearTimeout(peekTimer.current)
    setPeeking(false)
    closePinned()
  }
  // A mouse always enters the burger before it clicks it, so the click lands on a drawer the hover
  // already opened. Closing it then would flash the drawer open and shut; the click pins it instead,
  // and a second click closes it.
  const toggle = () => {
    if (pinned) close()
    else {
      if (!peeking) setReveal('press')
      close()
      openPinned()
    }
  }
  // The burger can appear under a mouse that has not moved: leaving the reader puts its back button
  // right there. Chrome still sends pointerenter then, so a closed drawer opens only on real movement.
  const peekEnter = (e: React.PointerEvent) => {
    if (e.pointerType !== 'mouse') return
    if (!opened && e.movementX === 0 && e.movementY === 0) return
    window.clearTimeout(peekTimer.current)
    if (!opened) setReveal('hover')
    setPeeking(true)
  }
  // The delay carries the pointer across the gap between the burger and the drawer below it. The
  // drawer's user and help menus open in portals outside it, so the peek holds while one is open.
  const endPeek = () => {
    if (navbarRef.current?.querySelector('[aria-expanded="true"]')) {
      peekTimer.current = window.setTimeout(endPeek, 250)
    } else setPeeking(false)
  }
  const peekLeave = (e: React.PointerEvent) => {
    if (e.pointerType !== 'mouse') return
    window.clearTimeout(peekTimer.current)
    peekTimer.current = window.setTimeout(endPeek, 250)
  }
  useEffect(() => () => window.clearTimeout(peekTimer.current), [])
  // Per device rather than per account: the same person wants the column on a desktop monitor and
  // the room on a tablet.
  const [navChoice, setNavChoice] = useState(readNavChoice)
  // A tablet-width window folds the sidebar by default: beside a 232px column the page is left with
  // a phone's width. Read synchronously so the first paint is already the right layout.
  const midWidth = useMediaQuery('(min-width: 48em) and (max-width: 63.9375em)', false, {
    getInitialValueInEffect: false,
  })
  const navCollapsed = navChoice ?? midWidth
  // The page's padding animates only while the sidebar folds or unfolds; see `[data-nav-moving]`.
  // Set in the same render as the change, so a fold the window width causes animates like a toggle.
  const [navMoving, setNavMoving] = useState(false)
  const [shownCollapsed, setShownCollapsed] = useState(navCollapsed)
  if (shownCollapsed !== navCollapsed) {
    setShownCollapsed(navCollapsed)
    setNavMoving(true)
  }
  useEffect(() => {
    if (!navMoving) return
    const timer = window.setTimeout(() => setNavMoving(false), 400)
    return () => window.clearTimeout(timer)
  }, [navMoving, shownCollapsed])
  const toggleNavCollapsed = () => {
    const next = !navCollapsed
    setNavChoice(next)
    close()
    try {
      localStorage.setItem(NAV_COLLAPSED_KEY, next ? '1' : '0')
    } catch {
      /* private mode: the choice holds for this visit only */
    }
  }
  // The navbar is a column, or a drawer when it is collapsed; a phone has neither, but a bar at the
  // bottom. Only the drawer can be closed, and a closed one is only translated off-screen, so it has
  // to be taken out of the tab order explicitly.
  const drawerClosed = navCollapsed && !opened
  const navbarRef = useRef<HTMLDivElement>(null)
  const burgerRef = useRef<HTMLButtonElement>(null)
  const { viewportRef: navViewportRef, more: navMore, update: updateNavMore } = useScrollMore()
  const { data: setup } = useSetupStatus()
  const { data: announcements } = useAnnouncements()
  const [langAnnounced, setLangAnnounced] = useState(false)
  const [appearanceAnnounced, setAppearanceAnnounced] = useState(false)
  if (announcements?.language && !langAnnounced) setLangAnnounced(true)
  if (announcements?.appearance && !appearanceAnnounced) setAppearanceAnnounced(true)
  const [discoveryAnnounced, setDiscoveryAnnounced] = useState(false)
  if (announcements?.sourceDiscovery && !discoveryAnnounced) setDiscoveryAnnounced(true)
  const { data: metadata, isError: metadataFailed } = useMetadataSettings()
  const { data: ui } = useUiSettings()
  const { can, singleUser } = useAuth()
  const { t } = useLingui()
  // localStorage decided the first paint; the stored preference is what follows the user here.
  useLanguageSync(ui?.language)

  // Both default to "available" while their settings load, so a tab doesn't flash away and back
  // on every visit. HomePage takes the opposite default for its own data, see the note there.
  // A failed settings request counts as unavailable, so the start page falls through to Home or the
  // library instead of waiting on an answer that is not coming.
  const discoverAvailable = metadata ? metadata.dumpPresent : !metadataFailed
  const homeEnabled = ui ? ui.homeLayout.enabled : true
  const isAdmin = can('Admin')
  const canAdd = can('AddSeries')
  const canImport = can('ImportLibrary')
  const canTrack = can('UseTrackers')
  const sections = navSections({
    isAdmin,
    discoverAvailable,
    homeEnabled,
    canAdd,
    canImport,
    canTrack,
    // An admin works the queue; anyone who has to ask for a series or a download wants to see what
    // happened to what they asked for. Someone holding both permissions never files one.
    requestsVisible: !singleUser && (isAdmin || !canAdd || !can('DownloadChapters')),
  })
  const allItems: NavItem[] = sections.flatMap((s) => s.items)
  const quickItems = allItems.filter((i) => READING_PATHS.includes(i.path))
  const { _ } = useLinguiReact()
  const { data: pendingRequests } = usePendingRequestCount(isAdmin && !singleUser)
  // The number Health opens on.
  const { data: needsYou } = useNeedsYouSummary()
  const healthIssues = needsYou?.health ?? 0
  const healthTone = needsYou?.healthBlocked ? 'danger' : 'warn'
  const waitingRequests = pendingRequests?.count ?? 0
  const badges = useMemo(
    (): NavBadges => ({
      '/requests': { count: waitingRequests },
      '/health': { count: healthIssues, tone: healthTone },
    }),
    [waitingRequests, healthIssues, healthTone],
  )
  const [paletteOpened, { open: openPalette, close: closePalette }] = useDisclosure(false)
  useShortcut('app.search', openPalette, { inFields: true })
  const [paletteWords, setPaletteWords] = useState('')
  useEffect(
    () =>
      onPaletteAsked((words) => {
        setPaletteWords(words)
        openPalette()
      }),
    [openPalette],
  )
  if (!paletteOpened && paletteWords) setPaletteWords('')
  // Latched like the wizard's own open state, so a language pick's cache clear can't unmount it.
  const [wizardWanted, setWizardWanted] = useState(false)
  if (isAdmin && setup?.completed === false && !wizardWanted) setWizardWanted(true)
  const pageName = usePageName()
  // The series page's own bar names the series there.
  const titleAway = usePageTitleAway(phone && !heroPage, location.pathname)
  const showScrolledTitle = Boolean(phone && !heroPage && pageName && titleAway)

  useEffect(() => {
    // Send anyone sitting on a page that has just become unavailable back through "/", which
    // resolves to whatever their start page is now allowed to be.
    const stranded =
      (!discoverAvailable && location.pathname.startsWith('/discover')) ||
      (!homeEnabled && location.pathname.startsWith('/home'))
    if (stranded) {
      navigate('/', { replace: true })
    }
  }, [discoverAvailable, homeEnabled, location.pathname, navigate])

  // Focus moves in only for a drawer someone asked for; a peek under a passing mouse must not take it.
  useEffect(() => {
    if (pinned) navbarRef.current?.querySelector<HTMLElement>('a.nav-link[href]')?.focus()
  }, [pinned])

  // A new page takes focus, so keyboard and screen reader users start at its content rather than on
  // the sidebar link they left. A control inside the page that changes the path (Discover's tabs)
  // still holds focus and keeps it; query-only changes such as Settings tabs never get here.
  const focusedPath = useRef(location.pathname)
  useEffect(() => {
    if (focusedPath.current === location.pathname) return
    focusedPath.current = location.pathname
    const main = document.getElementById('main')
    const active = document.activeElement
    if (!main || (active && active !== document.body && main.contains(active))) return
    main.focus({ preventScroll: true })
  }, [location.pathname])

  useEffect(() => {
    if (!opened) return
    const navbar = navbarRef.current
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape' || e.defaultPrevented) return
      // Focus elsewhere (a popover, a modal, a field in the page) means Escape is meant for that.
      const active = document.activeElement
      const inDrawer = !!active && (navbar?.contains(active) || burgerRef.current?.contains(active))
      if (!inDrawer && active && active !== document.body) return
      // One thing at a time: a list being picked from keeps its picks (SelectionBar listens too).
      e.preventDefault()
      window.clearTimeout(peekTimer.current)
      setPeeking(false)
      closePinned()
      if (navbar?.contains(document.activeElement)) burgerRef.current?.focus()
    }
    document.addEventListener('keydown', onKey)
    return () => document.removeEventListener('keydown', onKey)
  }, [opened, closePinned])

  return (
    <AppShell
      header={{ height: navCollapsed ? 58 : { base: 58, sm: 0 } }}
      // A breakpoint no screen reaches keeps Mantine in its mobile mode while the sidebar is collapsed,
      // where the navbar is an overlay and the page keeps its width.
      navbar={{ width: 232, breakpoint: navCollapsed ? 100000 : 'sm', collapsed: { mobile: !opened } }}
      transitionDuration={reduceMotion() ? 0 : pacedMs(DUR.medium)}
      // Folding the sidebar moves the page beside it; the drawer slides in from the edge.
      transitionTimingFunction={navMoving ? EASE_MOVE_CSS : EASE_CSS}
      padding="lg"
      className={navCollapsed ? 'nav-collapsed' : undefined}
      data-nav-moving={navMoving || undefined}
    >
      {/* Focuses rather than following the hash, which the router would keep in the URL. */}
      <a
        href="#main"
        className="skip-link"
        onClick={(e) => {
          e.preventDefault()
          document.getElementById('main')?.focus()
        }}
      >
        <Trans>Skip to content</Trans>
      </a>
      {/* Phone, or a collapsed sidebar. Otherwise the sidebar carries search, downloads and the
          bell, so the page starts at the top edge of the window. */}
      <AppShell.Header className="app-header" hiddenFrom={navCollapsed ? undefined : 'sm'}>
        <Group h="100%" className="app-header-row" justify="space-between" wrap="nowrap">
          <Group gap="sm" wrap="nowrap" className="app-header-lead">
            {/* The Health badge sits in the drawer, out of sight while it is shut. */}
            {!phone && (
              <span className="burger-wrap">
                <Burger
                  ref={burgerRef}
                  opened={opened}
                  onClick={toggle}
                  onPointerEnter={peekEnter}
                  onPointerMove={peeking ? undefined : peekEnter}
                  onPointerLeave={peekLeave}
                  size="sm"
                  aria-label={
                    healthIssues > 0 && !opened
                      ? plural(healthIssues, { one: 'Menu, # health problem', other: 'Menu, # health problems' })
                      : t`Menu`
                  }
                  aria-expanded={opened}
                  aria-controls="app-navbar"
                />
                {healthIssues > 0 && !opened && (
                  <span className="burger-dot" data-tone={healthTone} aria-hidden />
                )}
              </span>
            )}
            {/* Beside the sign, the page's name once its own heading has scrolled away. */}
            {phone ? (
              <span className="app-header-brand-slot" data-scrolled={showScrolledTitle || undefined}>
                <Link to="/" className="app-header-home" aria-label={t`Go to start page`}>
                  <span className="brand-mark" aria-hidden>
                    <IconBrandMark />
                  </span>
                </Link>
                <span className="app-header-title" aria-hidden={!showScrolledTitle || undefined}>
                  {pageName ?? ''}
                </span>
              </span>
            ) : (
              <span className="brand-mark" role="img" aria-label={t`Manga manager`} title={t`Manga manager`}>
                <IconBrandMark />
              </span>
            )}
            {navCollapsed && (
              <Group component="nav" gap={4} wrap="nowrap" visibleFrom="sm" aria-label={t`Quick links`}>
                {quickItems.map((item) => (
                  <Link
                    key={item.path}
                    to={item.path}
                    className="app-header-link"
                    data-active={isInSection(item, location.pathname)}
                  >
                    <item.icon size={18} />
                    {_(item.label)}
                  </Link>
                ))}
              </Group>
            )}
          </Group>
          <Group gap={4} wrap="nowrap" className="app-header-actions">
            {navCollapsed && (
              <Box visibleFrom="sm" className="app-header-search">
                <CommandPaletteTrigger onOpen={openPalette} />
              </Box>
            )}
            <NeedsYouPill />
            <ActivityButton />
            <NotificationBell />
            {phone && <UserMenu compact />}
          </Group>
        </Group>
      </AppShell.Header>

      {/* The collapsed navbar is a drawer over the page, and Mantine ships no scrim for it: without
          one there is nowhere to tap to dismiss it except the burger. Kept mounted so opacity fades
          in sync with the drawer. */}
      {navCollapsed && !phone && (
        <Box className="nav-scrim" data-open={pinned || undefined} aria-hidden onClick={close} />
      )}

      {!phone && (
        <AppShell.Navbar
          ref={navbarRef}
          id="app-navbar"
          aria-label={t`Main`}
          className="app-navbar"
          inert={drawerClosed}
          data-reveal={navCollapsed ? reveal : undefined}
          data-open={opened || undefined}
          onPointerEnter={peeking ? peekEnter : undefined}
          onPointerLeave={peeking ? peekLeave : undefined}
        >
          <Group gap={10} mt={4} mb={14} px={4} mih={44} wrap="nowrap" className="nav-brand-row">
            {/* A drawer opens under the header, which carries the mark already. */}
            {!navCollapsed && (
              <span className="brand-mark" role="img" aria-label={t`Manga manager`} title={t`Manga manager`}>
                <IconBrandMark />
              </span>
            )}
            <Text fz="var(--type-section)" lh={1} c="var(--ink-hi)" className="brand-wordmark">
              Maki
            </Text>
            <Tooltip label={navCollapsed ? t`Keep sidebar open` : t`Collapse sidebar`}>
              <ActionIcon
                visibleFrom="sm"
                variant="subtle"
                color="var(--neutral)"
                className="nav-collapse-toggle"
                onClick={toggleNavCollapsed}
                aria-label={navCollapsed ? t`Keep sidebar open` : t`Collapse sidebar`}
              >
                {navCollapsed ? <IconLayoutSidebarLeftExpand size={19} /> : <IconLayoutSidebarLeftCollapse size={19} />}
              </ActionIcon>
            </Tooltip>
          </Group>
          {!navCollapsed && (
            <Box visibleFrom="sm">
              <CommandPaletteTrigger onOpen={openPalette} />
            </Box>
          )}
          <AppShell.Section
            grow
            ref={navViewportRef}
            mt={{ base: 8, sm: 14 }}
            className="nav-scroll"
            onScroll={updateNavMore}
            data-fade-end={navMore || undefined}
          >
            <NavLinks
              sections={sections}
              onNavigate={close}
              badges={badges}
            />
          </AppShell.Section>
          <AppShell.Section>
            <SidebarFooter
              onNavigate={close}
              actions={
                navCollapsed ? undefined : (
                  <Group gap={2} wrap="nowrap" visibleFrom="sm">
                    <NeedsYouPill />
                    <ActivityButton position="top-start" />
                    <NotificationBell position="top-start" />
                  </Group>
                )
              }
            />
          </AppShell.Section>
        </AppShell.Navbar>
      )}

      {/* Zeroes the shell padding on the series page, whose hero band bleeds to the window edges. */}
      <AppShell.Main
        className={heroPage ? 'app-main-hero' : undefined}
        data-series-full-width={heroPage && fullWidthSeriesPage ? '' : undefined}
        id="main"
        tabIndex={-1}
      >
        {/* The series hero carries its own copy inside the band, so the art still reaches the top. */}
        {!heroPage && <OfflineBanner />}
        {/* One boundary around the whole switch rather than one per lazy route: only a single
            route is ever resolving, and a shared fallback keeps the loader identical everywhere.
            The error boundary sits inside the shell on purpose, so a page that throws leaves the
            nav and header standing. */}
        <RouteErrorBoundary>
        <Suspense fallback={<RouteFallback />}>
          <KeptPages homeEnabled={homeEnabled} Home={HomePage} Library={LibraryPage} Discover={DiscoverPage} />
          <Routes>
            <Route
              path="/"
              element={
                <StartPageRedirect
                  discoverAvailable={discoverAvailable}
                  discoverKnown={metadata !== undefined || metadataFailed}
                />
              }
            />
            {/* Kept mounted while Home is off so a bookmark lands somewhere real rather than on a
                blank router miss; the effect above bounces it out through "/". */}
            <Route
              path="/home"
              element={homeEnabled ? null : <Navigate to="/library" replace />}
            />
            <Route path="/library" element={null} />
            <Route path="/library/archived" element={null} />
            <Route path="/series/:id" element={<SeriesDetailPage />} />
            <Route path="/add" element={<AddSeriesPage />} />
            <Route path="/creator/:name" element={<CreatorPage />} />
            <Route path="/discover/:tab?" element={null} />
            <Route
              path="/import"
              element={canImport ? <ImportPage /> : <Navigate to="/" replace />}
            />
            <Route path="/activity" element={<ActivityPage />} />
            <Route path="/requests" element={<RequestsPage />} />
            <Route
              path="/scrobble"
              element={canTrack ? <ScrobblePage /> : <Navigate to="/" replace />}
            />
            <Route path="/stats" element={<StatsPage />} />
            <Route path="/notifications" element={<NotificationsPage />} />
            {/* The page was called Rewind until the all-time tab arrived. Bookmarks and any link
                already out there keep working. */}
            <Route path="/rewind" element={<Navigate replace to="/stats" />} />
            <Route path="/settings" element={<SettingsPage />} />
            <Route
              path="/settings/page-conversion"
              element={isAdmin ? <PageConversionWizardPage /> : <Navigate to="/" replace />}
            />
            <Route path="/health" element={isAdmin ? <HealthPage /> : <Navigate to="/" replace />} />
            {/* Signing in leaves the address as it was. */}
            <Route path="/login" element={<Navigate replace to="/" />} />
            <Route path="*" element={<NotFoundPage />} />
          </Routes>
        </Suspense>
        </RouteErrorBoundary>
      </AppShell.Main>
      {/* After the page, so Tab reaches it first. */}
      {phone && (
        <>
          <LastChapterStrip />
          <PhoneBar items={allItems} badges={badges} searchOpen={paletteOpened} onSearch={openPalette} />
        </>
      )}
      <div className="scroll-shield" aria-hidden />

      <LazyOverlay
        open={paletteOpened}
        onFailed={() => {
          CommandPaletteModal.reset()
          closePalette()
        }}
      >
        {(committed) => (
          <CommandPaletteModal
            navItems={allItems}
            waiting={badges}
            opened={committed && paletteOpened}
            startWith={paletteWords}
            onClose={closePalette}
          />
        )}
      </LazyOverlay>

      {/* Opens itself off the setup flag, latched so a language pick's cache clear can't close it. */}
      {isAdmin && wizardWanted && (
        <LazyBoundary onError={SetupWizard.reset}>
          <Suspense fallback={null}>
            <SetupWizard />
          </Suspense>
        </LazyBoundary>
      )}
      {/* Only once the instance is past first-run: the wizard owns the screen while it is up, and
          nobody being handed a brand-new Maki needs to be told what changed in it. */}
      {setup?.completed && langAnnounced && (
        <Suspense fallback={null}>
          <LanguageAnnouncementModal />
        </Suspense>
      )}
      {setup?.completed && appearanceAnnounced && (
        <Suspense fallback={null}>
          <AppearanceAnnouncementModal />
        </Suspense>
      )}
      {isAdmin && setup?.completed && discoveryAnnounced && (
        <Suspense fallback={null}>
          <SourceDiscoveryAnnouncementModal />
        </Suspense>
      )}
      {/* Owns a toast, not a piece of the page, so it sits outside Main and renders nothing. */}
      {isAdmin && <MetadataDumpProgress quiet={!setup?.completed} />}
      <CardProgressSync />
    </AppShell>
  )
}

/**
 * Resolves "/" to the configured start page with a *replacing* navigation, so "/" stays a valid
 * bookmark, the back button is unaffected, and the nav highlight and page title work off the real
 * path with no special cases.
 *
 * Renders a loader rather than a default page while the setting is in flight: rendering Home and
 * swapping it out is a visible flash of the wrong page on every cold load.
 *
 * Both fallbacks are load-bearing, not politeness. AppShellRoutes bounces /discover → / when the
 * local MangaBaka database is missing and /home → / when Home is switched off, so a "/" that
 * redirected to either unconditionally would ping-pong forever. Waiting for `discoverKnown` avoids
 * a one-frame trip through that guard, since metadata settings default to "available" while they
 * load; the Home flag needs no equivalent because it arrives with the start page itself.
 */
function StartPageRedirect({
  discoverAvailable,
  discoverKnown,
}: {
  discoverAvailable: boolean
  discoverKnown: boolean
}) {
  // list-state: only picks a redirect; a failed load resolves to the default start page
  const { data: ui, isPending } = useUiSettings()

  if (isPending || (ui?.startPage === 'discover' && !discoverKnown)) {
    return <DelayedLoader />
  }

  const target = resolveStartPageTarget(ui, discoverAvailable)
  rememberStartPageTarget(target)

  return <Navigate to={target} replace />
}

export default App
