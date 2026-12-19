import { ActionIcon, AppShell, Box, Burger, Group, Stack, Text } from '@mantine/core'
import { useDisclosure, useMediaQuery } from '@mantine/hooks'
import { IconArrowLeft, IconLayoutSidebarLeftCollapse, IconLayoutSidebarLeftExpand } from './lib/icons'
import { Suspense, useCallback, useEffect, useRef, useState, type ComponentType, type ReactNode } from 'react'
import { Link, Navigate, Route, Routes, useLocation, useNavigate } from 'react-router-dom'
import { useAnnouncements, useHealth, useMetadataSettings, useSetupStatus, useUiSettings } from './api/hooks'
import { usePrefetchRoutesDataOnHover } from './api/bundles'
import { usePendingRequestCount } from './api/requests'
import { useLiveEvents } from './api/signalr'
import { AuthProvider, useAuth } from './auth/AuthProvider'
import { OfflineBanner } from './components/OfflineBanner'
import { OfflineSync } from './pwa/OfflineSync'
import { CommandPaletteTrigger } from './components/CommandPaletteTrigger'
import { loadCommandPalette } from './components/commandPaletteChunk'
import { LazyBoundary, LazyOverlay } from './components/LazyOverlay'
import { retryableLazy } from './lib/retryableLazy'
import { IconBrandMark } from './components/IconBrandMark'
import { NotificationBell } from './components/NotificationBell'
import { ActivityButton } from './components/ActivityButton'
import MetadataDumpProgress from './components/MetadataDumpProgress'
import SidebarFooter from './components/layout/SidebarFooter'
import { NavHistoryProvider, ScrollMemory } from './lib/navHistory'
import { TipLayer } from './components/ui/TipLayer'
import { EmptyState } from './components/ui/EmptyState'
import { DelayedLoader } from './components/ui/DelayedLoader'
import { RouteErrorBoundary } from './components/RouteErrorBoundary'
import { useLanguageSync } from './i18n-context'
import { ensureCatalogGroup, type CatalogGroup } from './i18n'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { useLingui as useLinguiReact } from '@lingui/react'
import { navSections, isActive, isInSection } from './nav'
import { DocumentTitle, DocumentTitleProvider, usePageName } from './lib/documentTitle'
import { lazyRoute, preloadRoutes, preloadRoutesOnIntent } from './lib/routePreload'
import { SoFarSyncAskDialog } from './components/SoFarSyncAskDialog'
import { KeptPages } from './components/layout/KeptPages'
import { CardProgressSync } from './components/CardProgressSync'
import { useFullWidthSeriesPage } from './lib/seriesPageWidth'
import { rememberStartPageTarget, resolveStartPageTarget } from './lib/startPage'
import { pageScroller } from './lib/pageScroll'
import { reduceMotion } from './lib/a11yPrefs'
import { DUR, EASE_CSS, pacedMs } from './lib/motion'
import { useShortcut } from './lib/shortcuts'
import { Tooltip } from './components/ui/Tooltip'

const cat = (g: CatalogGroup, soft = false) => (soft ? ensureCatalogGroup(g).catch(() => {}) : ensureCatalogGroup(g))
const withDeps = <T,>(load: () => Promise<T>, ...deps: (() => Promise<unknown>)[]) => () =>
  Promise.all([load(), ...deps.map((d) => d())]).then(([m]) => m)
const named = <K extends string, T extends Record<K, ComponentType>>(
  load: () => Promise<T>,
  key: K,
  ...deps: (() => Promise<unknown>)[]
) => () => Promise.all([load(), ...deps.map((d) => d())]).then(([m]) => ({ default: m[key] }))

const loadHomePage = withDeps(
  () => import('./pages/HomePage'),
  () => import('./styles/home.css'),
  () => import('./styles/hero-views.css'),
)
if (typeof window !== 'undefined' && /^\/(home\/?)?$/.test(window.location.pathname)) void loadHomePage().catch(() => {})

const HomePage = lazyRoute(loadHomePage, '/home')
const LibraryPage = lazyRoute(withDeps(() => import('./pages/LibraryPage'), () => import('./styles/library.css')), '/library')
const LoginPage = retryableLazy(named(() => import('./pages/LoginPage'), 'LoginPage', () => cat('setup', true)))
const OfflineStartPage = retryableLazy(named(() => import('./auth/OfflineStartPage'), 'OfflineStartPage', () => cat('setup', true)))
const SetupAccountPage = retryableLazy(named(() => import('./pages/SetupAccountPage'), 'SetupAccountPage', () => cat('setup', true)))
const MetadataGatePage = retryableLazy(withDeps(() => import('./pages/MetadataGatePage'), () => cat('setup', true)))
const LanguageAnnouncementModal = retryableLazy(() => import('./components/LanguageAnnouncementModal'))
const AppearanceAnnouncementModal = retryableLazy(() => import('./components/AppearanceAnnouncementModal'))

const SeriesDetailPage = lazyRoute(
  withDeps(
    () => import('./pages/SeriesDetailPage'),
    () => import('./styles/series.css'),
    () => import('./styles/hero-views.css'),
    () => cat('series', true),
    () => cat('glossary', true),
    () => cat('ops', true),
  ),
  '/series/',
  { idle: true },
)
const AddSeriesPage = lazyRoute(withDeps(() => import('./pages/AddSeriesPage'), () => cat('glossary', true)), '/add')
const CreatorPage = lazyRoute(withDeps(() => import('./pages/CreatorPage'), () => cat('glossary', true)), '/creator/')
const ActivityPage = lazyRoute(
  withDeps(() => import('./pages/ActivityPage'), () => import('./styles/activity.css'), () => cat('activity', true)),
  '/activity',
  { idle: 'later' },
)
const RequestsPage = lazyRoute(() => import('./pages/RequestsPage'), '/requests')
const DiscoverPage = lazyRoute(
  withDeps(() => import('./pages/DiscoverPage'), () => cat('discover'), () => cat('glossary')),
  '/discover',
  { idle: true },
)
const ImportPage = lazyRoute(withDeps(() => import('./pages/ImportPage'), () => cat('ops')), '/import')
const ScrobblePage = lazyRoute(
  withDeps(() => import('./pages/ScrobblePage'), () => import('./styles/scrobble.css'), () => cat('ops')),
  '/scrobble',
)
const StatsPage = lazyRoute(withDeps(() => import('./pages/StatsPage'), () => cat('stats')), '/stats', { idle: 'later' })
const NotificationsPage = lazyRoute(() => import('./pages/NotificationsPage'), '/notifications')
const SettingsPage = lazyRoute(
  withDeps(
    () => import('./pages/SettingsPage'),
    () => cat('settings'),
    () => import('./pages/settings/tabChunks').then((m) => m.settingsTabReady()),
  ),
  '/settings',
  { idle: 'later' },
)
const HealthPage = lazyRoute(withDeps(() => import('./pages/HealthPage'), () => cat('health')), '/health', { idle: 'later' })
const PageConversionWizardPage = lazyRoute(
  withDeps(() => import('./pages/PageConversionWizardPage'), () => cat('settings')),
  '/settings/page-conversion',
)
const ReaderPage = lazyRoute(withDeps(() => import('./pages/reader/ReaderPage'), () => cat('reader', true)), '/read/', { idle: true })
const CommandPaletteModal = retryableLazy(() => loadCommandPalette().then((m) => ({ default: m.CommandPaletteModal })))
const SetupWizard = retryableLazy(
  withDeps(() => import('./components/SetupWizard'), () => cat('settings', true), () => cat('setup', true)),
)

const NAV_COLLAPSED_KEY = 'sidebar-collapsed'
function readNavChoice(): boolean | null {
  try {
    const s = localStorage.getItem(NAV_COLLAPSED_KEY)
    return s === '1' ? true : s === '0' ? false : null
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

function RouteFallback() {
  return <DelayedLoader />
}

function BrandMark({ className, hidden }: { className?: string; hidden?: boolean }) {
  const { t } = useLingui()
  const label = t`Manga manager`
  return (
    <span
      className={className ? `brand-mark ${className}` : 'brand-mark'}
      role="img"
      aria-label={label}
      title={label}
      aria-hidden={hidden || undefined}
    >
      <IconBrandMark />
    </span>
  )
}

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
  badges?: Record<string, { count: number; tone?: 'warn' | 'danger' }>
}) {
  const { pathname } = useLocation()
  const { _ } = useLinguiReact()
  return (
    <Stack gap={22} className="nav-sections">
      {sections.map((section) => (
        <Stack key={section.label.id} gap={2}>
          <Text className="nav-section-label" mb={2}>{_(section.label)}</Text>
          {section.items.map((item) => {
            const badge = badges?.[item.path]
            const count = badge?.count ?? 0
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
                  <span className="nav-count tnum" data-tone={badge?.tone}>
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
      <NavHistoryProvider>
        <ScrollMemory />
        <AuthGate />
        <TipLayer />
      </NavHistoryProvider>
    </AuthProvider>
  )
}

function AuthGate() {
  const { pathname } = useLocation()
  const { me, loading, setupNeeded, offline } = useAuth()
  if (loading) return <RouteFallback />
  if (setupNeeded) return <Suspense fallback={<RouteFallback />}><SetupAccountPage /></Suspense>
  if (!me) return <Suspense fallback={<RouteFallback />}>{offline ? <OfflineStartPage /> : <LoginPage />}</Suspense>

  return (
    <DocumentTitleProvider>
      <LiveEvents />
      <OfflineSync />
      <SoFarSyncAskDialog />
      <DocumentTitle />
      <MetadataGate>
        {pathname.startsWith('/read/') ? (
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

const openToAdminsWithoutDump = (p: string) => p === '/settings' || p.startsWith('/settings/') || p === '/health' || p.startsWith('/health/')

function MetadataGate({ children }: { children: ReactNode }) {
  const { pathname } = useLocation()
  const isAdmin = useAuth().can('Admin')
  const { data: metadata } = useMetadataSettings()
  const { data: setup } = useSetupStatus()
  if (metadata?.dumpPresent !== false || pathname.startsWith('/read/')) return children
  if (isAdmin && setup === undefined) return <RouteFallback />
  if (isAdmin && (!setup?.completed || openToAdminsWithoutDump(pathname))) return children
  return <Suspense fallback={<RouteFallback />}><MetadataGatePage /></Suspense>
}

function LiveEvents() {
  useLiveEvents()
  return null
}

function usePageTitleAway(active: boolean, pathname: string) {
  const [away, setAway] = useState(false)
  useEffect(() => {
    if (!active) return
    setAway(false)
    let observer: IntersectionObserver | null = null
    const settle = window.setTimeout(() => {
      const heading = [...document.querySelectorAll('main h1')].find((h) => h.getClientRects().length > 0)
      if (!heading) return setAway(true)
      if (typeof IntersectionObserver === 'undefined') return setAway(heading.getBoundingClientRect().bottom < 64)
      observer = new IntersectionObserver(
        (entries) => { const last = entries[entries.length - 1]; if (last) setAway(!last.isIntersecting) },
        { root: pageScroller(), rootMargin: '-64px 0px 0px 0px', threshold: 0 },
      )
      observer.observe(heading)
    }, 400)
    return () => { window.clearTimeout(settle); observer?.disconnect() }
  }, [active, pathname])
  return away
}

function AppShellRoutes() {
  const { pathname } = useLocation()
  const navigate = useNavigate()
  const heroPage = /^\/series\/\d+(?:\/|$)/.test(pathname)
  const [fullWidthSeriesPage] = useFullWidthSeriesPage()
  usePrefetchRoutesDataOnHover()
  useEffect(() => preloadRoutes(), [])
  useEffect(() => preloadRoutesOnIntent(), [])

  const [pinned, { open: openPinned, close: closePinned }] = useDisclosure()
  const [peeking, setPeeking] = useState(false)
  const [reveal, setReveal] = useState<'hover' | 'press'>('press')
  const peekTimer = useRef(0)
  const navbarRef = useRef<HTMLDivElement>(null)
  const burgerRef = useRef<HTMLButtonElement>(null)
  const opened = pinned || peeking

  const close = () => { window.clearTimeout(peekTimer.current); setPeeking(false); closePinned() }
  const toggle = () => {
    if (pinned) close()
    else { if (!peeking) setReveal('press'); close(); openPinned() }
  }
  const peekEnter = (e: React.PointerEvent) => {
    if (e.pointerType !== 'mouse' || (!opened && e.movementX === 0 && e.movementY === 0)) return
    window.clearTimeout(peekTimer.current)
    if (!opened) setReveal('hover')
    setPeeking(true)
  }
  const endPeek = () => {
    if (navbarRef.current?.querySelector('[aria-expanded="true"]')) peekTimer.current = window.setTimeout(endPeek, 250)
    else setPeeking(false)
  }
  const peekLeave = (e: React.PointerEvent) => {
    if (e.pointerType !== 'mouse') return
    window.clearTimeout(peekTimer.current)
    peekTimer.current = window.setTimeout(endPeek, 250)
  }
  useEffect(() => () => window.clearTimeout(peekTimer.current), [])

  const [navChoice, setNavChoice] = useState(readNavChoice)
  const midWidth = useMediaQuery('(min-width: 48em) and (max-width: 63.9375em)', false, { getInitialValueInEffect: false })
  const phone = useMediaQuery('(max-width: 47.9375em)', false, { getInitialValueInEffect: false })
  const navCollapsed = navChoice ?? midWidth
  const [navMoving, setNavMoving] = useState(false)
  const [shownCollapsed, setShownCollapsed] = useState(navCollapsed)
  if (shownCollapsed !== navCollapsed) { setShownCollapsed(navCollapsed); setNavMoving(true) }
  useEffect(() => {
    if (!navMoving) return
    const timer = window.setTimeout(() => setNavMoving(false), 400)
    return () => window.clearTimeout(timer)
  }, [navMoving, shownCollapsed])
  const toggleNavCollapsed = () => {
    const next = !navCollapsed
    setNavChoice(next)
    close()
    try { localStorage.setItem(NAV_COLLAPSED_KEY, next ? '1' : '0') } catch { /* private mode */ }
  }

  const drawerClosed = (navCollapsed || phone) && !opened
  const { viewportRef: navViewportRef, more: navMore, update: updateNavMore } = useScrollMore()
  const { data: setup } = useSetupStatus()
  const { data: announcements } = useAnnouncements()
  const [langAnnounced, setLangAnnounced] = useState(false)
  const [appearanceAnnounced, setAppearanceAnnounced] = useState(false)
  if (announcements?.language && !langAnnounced) setLangAnnounced(true)
  if (announcements?.appearance && !appearanceAnnounced) setAppearanceAnnounced(true)
  const { data: metadata, isError: metadataFailed } = useMetadataSettings()
  const { data: ui } = useUiSettings()
  const { can, singleUser } = useAuth()
  const { t } = useLingui()
  const { _ } = useLinguiReact()
  useLanguageSync(ui?.language)

  const discoverAvailable = metadata ? metadata.dumpPresent : !metadataFailed
  const homeEnabled = ui ? ui.homeLayout.enabled : true
  const isAdmin = can('Admin')
  const canAdd = can('AddSeries')
  const canImport = can('ImportLibrary')
  const canTrack = can('UseTrackers')
  const sections = navSections({
    isAdmin, discoverAvailable, homeEnabled, canAdd, canImport, canTrack,
    requestsVisible: !singleUser && (isAdmin || !canAdd || !can('DownloadChapters')),
  })
  const allItems = sections.flatMap((s) => s.items)
  const quickItems = allItems.filter((i) => ['/home', '/library', '/discover'].includes(i.path))
  const { data: pendingRequests } = usePendingRequestCount(isAdmin && !singleUser)
  const { data: health } = useHealth(isAdmin)
  const healthIssues = health?.length ?? 0
  const healthTone = health?.some((h) => h.severity === 'error') ? 'danger' : 'warn'
  const [paletteOpened, { open: openPalette, close: closePalette }] = useDisclosure(false)
  useShortcut('app.search', openPalette, { inFields: true })
  const [wizardWanted, setWizardWanted] = useState(false)
  if (isAdmin && setup?.completed === false && !wizardWanted) setWizardWanted(true)
  const pageName = usePageName()
  const titleAway = usePageTitleAway(phone, pathname)
  const showScrolledTitle = Boolean(phone && pageName && titleAway)

  useEffect(() => {
    if ((!discoverAvailable && pathname.startsWith('/discover')) || (!homeEnabled && pathname.startsWith('/home'))) {
      navigate('/', { replace: true })
    }
  }, [discoverAvailable, homeEnabled, pathname, navigate])

  useEffect(() => {
    if (pinned) navbarRef.current?.querySelector<HTMLElement>('a.nav-link[href]')?.focus()
  }, [pinned])

  const focusedPath = useRef(pathname)
  useEffect(() => {
    if (focusedPath.current === pathname) return
    focusedPath.current = pathname
    const main = document.getElementById('main')
    const active = document.activeElement
    if (!main || (active && active !== document.body && main.contains(active))) return
    main.focus({ preventScroll: true })
  }, [pathname])

  useEffect(() => {
    if (!opened) return
    const navbar = navbarRef.current
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape' || e.defaultPrevented) return
      const active = document.activeElement
      if (active && active !== document.body && !navbar?.contains(active) && !burgerRef.current?.contains(active)) return
      window.clearTimeout(peekTimer.current)
      setPeeking(false)
      closePinned()
      if (navbar?.contains(document.activeElement)) burgerRef.current?.focus()
    }
    document.addEventListener('keydown', onKey)
    return () => document.removeEventListener('keydown', onKey)
  }, [opened, closePinned])

  const routes: [string, ReactNode][] = [
    ['/', <StartPageRedirect discoverAvailable={discoverAvailable} discoverKnown={metadata !== undefined || metadataFailed} />],
    ['/home', homeEnabled ? null : <Navigate to="/library" replace />],
    ['/library', null],
    ['/library/archived', null],
    ['/series/:id', <SeriesDetailPage />],
    ['/add', <AddSeriesPage />],
    ['/creator/:name', <CreatorPage />],
    ['/discover/:tab?', null],
    ['/import', canImport ? <ImportPage /> : <Navigate to="/" replace />],
    ['/activity', <ActivityPage />],
    ['/requests', <RequestsPage />],
    ['/scrobble', canTrack ? <ScrobblePage /> : <Navigate to="/" replace />],
    ['/stats', <StatsPage />],
    ['/notifications', <NotificationsPage />],
    ['/rewind', <Navigate replace to="/stats" />],
    ['/settings', <SettingsPage />],
    ['/settings/page-conversion', isAdmin ? <PageConversionWizardPage /> : <Navigate to="/" replace />],
    ['/health', isAdmin ? <HealthPage /> : <Navigate to="/" replace />],
    ['*', <NotFoundPage />],
  ]

  const sidebarToggleLabel = navCollapsed ? t`Keep sidebar open` : t`Collapse sidebar`

  return (
    <AppShell
      header={{ height: navCollapsed ? 58 : { base: 58, sm: 0 } }}
      navbar={{ width: 232, breakpoint: navCollapsed ? 100000 : 'sm', collapsed: { mobile: !opened } }}
      transitionDuration={reduceMotion() ? 0 : pacedMs(DUR.medium)}
      transitionTimingFunction={EASE_CSS}
      padding="lg"
      className={navCollapsed ? 'nav-collapsed' : undefined}
      data-nav-moving={navMoving || undefined}
    >
      <a href="#main" className="skip-link" onClick={(e) => { e.preventDefault(); document.getElementById('main')?.focus() }}>
        <Trans>Skip to content</Trans>
      </a>
      <AppShell.Header className="app-header" hiddenFrom={navCollapsed ? undefined : 'sm'}>
        <Group h="100%" className="app-header-row" justify="space-between" wrap="nowrap">
          <Group gap="sm" wrap="nowrap" className="app-header-lead">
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
              {healthIssues > 0 && !opened && <span className="burger-dot" data-tone={healthTone} aria-hidden />}
            </span>
            {phone ? (
              <span className="app-header-brand-slot" data-scrolled={showScrolledTitle || undefined}>
                <BrandMark className="app-header-brand" hidden={showScrolledTitle} />
                <span className="app-header-title" aria-hidden={!showScrolledTitle || undefined}>{pageName ?? ''}</span>
              </span>
            ) : (
              <BrandMark />
            )}
            {navCollapsed && (
              <Group component="nav" gap={4} wrap="nowrap" visibleFrom="sm" aria-label={t`Quick links`}>
                {quickItems.map((item) => (
                  <Link key={item.path} to={item.path} className="app-header-link" data-active={isInSection(item, pathname)}>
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
            <Box hiddenFrom={navCollapsed ? 'sm' : undefined}>
              <CommandPaletteTrigger onOpen={openPalette} variant="icon" />
            </Box>
            <ActivityButton />
            <NotificationBell />
          </Group>
        </Group>
      </AppShell.Header>

      <Box
        className="nav-scrim"
        hiddenFrom={navCollapsed ? undefined : 'sm'}
        data-open={pinned || undefined}
        aria-hidden
        onClick={close}
      />

      <AppShell.Navbar
        ref={navbarRef}
        id="app-navbar"
        aria-label={t`Main`}
        className="app-navbar"
        inert={drawerClosed}
        data-reveal={navCollapsed || phone ? reveal : undefined}
        data-open={opened || undefined}
        onPointerEnter={peeking ? peekEnter : undefined}
        onPointerLeave={peeking ? peekLeave : undefined}
      >
        <Group gap={10} mt={4} mb={14} px={4} mih={44} wrap="nowrap" className="nav-brand-row">
          <BrandMark />
          <Text fz="var(--type-section)" lh={1} c="var(--ink-hi)" className="brand-wordmark">Maki</Text>
          <Tooltip label={sidebarToggleLabel}>
            <ActionIcon
              visibleFrom="sm"
              variant="subtle"
              color="var(--neutral)"
              className="nav-collapse-toggle"
              onClick={toggleNavCollapsed}
              aria-label={sidebarToggleLabel}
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
            badges={{ '/requests': { count: pendingRequests?.count ?? 0 }, '/health': { count: healthIssues, tone: healthTone } }}
          />
        </AppShell.Section>
        <AppShell.Section>
          <SidebarFooter
            onNavigate={close}
            actions={
              navCollapsed ? undefined : (
                <Group gap={2} wrap="nowrap" visibleFrom="sm">
                  <ActivityButton position="top-start" />
                  <NotificationBell position="top-start" />
                </Group>
              )
            }
          />
        </AppShell.Section>
      </AppShell.Navbar>

      <AppShell.Main
        className={heroPage ? 'app-main-hero' : undefined}
        data-series-full-width={heroPage && fullWidthSeriesPage ? '' : undefined}
        id="main"
        tabIndex={-1}
      >
        {!heroPage && <OfflineBanner />}
        <RouteErrorBoundary>
          <Suspense fallback={<RouteFallback />}>
            <KeptPages homeEnabled={homeEnabled} Home={HomePage} Library={LibraryPage} Discover={DiscoverPage} />
            <Routes>
              {routes.map(([path, element]) => (
                <Route key={path} path={path} element={element} />
              ))}
            </Routes>
          </Suspense>
        </RouteErrorBoundary>
      </AppShell.Main>

      <LazyOverlay open={paletteOpened} onFailed={() => { CommandPaletteModal.reset(); closePalette() }}>
        {(committed) => <CommandPaletteModal navItems={allItems} opened={committed && paletteOpened} onClose={closePalette} />}
      </LazyOverlay>

      {isAdmin && wizardWanted && (
        <LazyBoundary onError={SetupWizard.reset}>
          <Suspense fallback={null}><SetupWizard /></Suspense>
        </LazyBoundary>
      )}
      {setup?.completed && langAnnounced && <Suspense fallback={null}><LanguageAnnouncementModal /></Suspense>}
      {setup?.completed && appearanceAnnounced && <Suspense fallback={null}><AppearanceAnnouncementModal /></Suspense>}
      {isAdmin && <MetadataDumpProgress quiet={!setup?.completed} />}
      <CardProgressSync />
    </AppShell>
  )
}

function StartPageRedirect({ discoverAvailable, discoverKnown }: { discoverAvailable: boolean; discoverKnown: boolean }) {
  // list-state: only picks a redirect; a failed load resolves to the default start page
  const { data: ui, isPending } = useUiSettings()
  if (isPending || (ui?.startPage === 'discover' && !discoverKnown)) return <DelayedLoader />
  const target = resolveStartPageTarget(ui, discoverAvailable)
  rememberStartPageTarget(target)
  return <Navigate to={target} replace />
}

export default App
