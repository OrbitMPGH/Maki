// First, so its Escape listener runs ahead of every modal's (see the module).
import './components/ui/confirmEscape'
import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { AppToaster, notifications } from './lib/toast'
import { MutationCache, QueryCache, QueryClient, QueryClientProvider, notifyManager } from '@tanstack/react-query'
import { unstable_HistoryRouter as HistoryRouter } from 'react-router-dom'
import '@mantine/core/styles.css'
// Bundled rather than linked from a font CDN: a self-hosted instance may have no internet, and
// the theme's font stack named a face without anything ever loading it. Onest carries Cyrillic, so
// the Russian locale sets in the same face as the rest.
import '@fontsource-variable/onest'
import './fonts/bricolage-grotesque.css'
import './theme.css'
import './styles/discover-cards.css'
// Before App: decides whether the window or the shell's <main> scrolls.
import './lib/pageScroll'
import './lib/pageScrolling'
import './lib/coverFallback'
import './lib/scrollFades'
import './lib/tabIndicator'
import { appHistory, holdCaptureWhile, nameSeriesWith, PageTransitionCommit } from './lib/pageTransition'
import { mindModalEntries } from './lib/useModalHistory'
// Loaded with the app: its listener has to come before the router's.
import './lib/useLeaveGuard'
import { preloadRouteAsync, reloadForChunkError } from './lib/routePreload'
import { AppThemeProvider } from './theme-context'
import { AppI18nProvider } from './i18n-context'
import { i18n, loadLocale, resolveInitialLocale } from './i18n'
import App from './App.tsx'
import { ApiError, isOfflineUnavailable, UnauthorizedError } from './api/client'
import { hydratePreloadedBoot } from './api/bundles'
import { SERIES_LIST_KEY, seriesDetailKey, type MetadataSettings, type UiSettings } from './api/hooks'
import type { SeriesDto } from './api/types'
import {
  isDiscoverAvailable,
  readRememberedStartPageTarget,
  rememberStartPageTarget,
  resolveStartPageTarget,
} from './lib/startPage'
import { ME_QUERY_KEY, type Me } from './api/auth'
import { syncSkeletonPulses } from './lib/skeletonSync'
import { reportUnlessShownInline } from './lib/inlineErrors'
import { pwaSupported, registerServiceWorker } from './lib/pwa/serviceWorker'

syncSkeletonPulses()
mindModalEntries(appHistory)
// Replace TanStack Query's default setTimeout(cb, 0) notification scheduler with queueMicrotask
// to avoid Chrome Windows timer-queue overhead when dozens of queries mount or settle together.
notifyManager.setScheduler(queueMicrotask)

// A tab that loaded index.html before an upgrade asks for hashed chunk names that no longer exist
// on its next navigation; the import rejects and the page would go blank. Reload once so the new
// index.html and chunks come down together. The timestamp guard stops a reload loop when the
// chunks are genuinely unreachable; the route error boundary then shows a message instead.
window.addEventListener('vite:preloadError', (event) => {
  if (reloadForChunkError()) event.preventDefault()
})

/**
 * One place that reports failures, so no call site can swallow one by forgetting a handler,
 * which is exactly how the series monitor toggle ended up reverting silently. Call sites only
 * need their own `onError` for extra work (resetting local state); the toast is automatic.
 *
 * A call site never toasts the server's own message, that is this handler's job. `meta.errorMessage`
 * overrides the text; `meta.silent` opts out entirely for flows that show failure inline (bulk
 * actions with per-row results) or word it themselves in an `onError`. `meta.inlineNotFound` drops
 * only a 404, for pages that render their own not-found state. `meta.silentCodes` drops the listed
 * error codes, for a form that shows them under their field.
 */
const recentErrorToasts = new Map<string, number>()
const ERROR_TOAST_DEDUPE_MS = 3000

function reportError(error: unknown, meta?: Record<string, unknown>) {
  if (meta?.silent) return
  if (meta?.inlineNotFound && error instanceof ApiError && error.status === 404) return
  // Codes the form shows on the field they belong to.
  if (Array.isArray(meta?.silentCodes) && error instanceof ApiError && meta.silentCodes.includes(error.code)) return
  // A call site's own wording describes a server failure; "not available offline" is the truer one.
  const message =
    typeof meta?.errorMessage === 'string' && !isOfflineUnavailable(error)
      ? meta.errorMessage
      : error instanceof Error
        ? error.message
        : String(error)
  // A page mounting several queries while the API is down fails them all with the same text at
  // once; one toast says it.
  const now = Date.now()
  const last = recentErrorToasts.get(message)
  if (last !== undefined && now - last < ERROR_TOAST_DEDUPE_MS) return
  recentErrorToasts.set(message, now)
  notifications.show({ message, color: 'var(--danger)' })
}

function isFinalClientError(error: unknown): boolean {
  if (error instanceof UnauthorizedError) return true
  // Nothing saved on this device; asking the worker again gives the same answer.
  if (isOfflineUnavailable(error)) return true
  if (!(error instanceof ApiError)) return false
  return error.status >= 400 && error.status < 500 && error.status !== 408 && error.status !== 429
}

// With a service worker the network is not the only source: queries must reach it while the browser
// says it is offline ('online' mode would pause them), and a mutation should fail on the worker's
// 503 at once rather than wait and fire whenever the connection returns.
const withWorker = pwaSupported()

const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      // A 4xx (not-found, forbidden, validation) won't change on a second try; retrying only delays
      // the page's own state. Timeouts and rate limits are the 4xx worth another go.
      retry: (failureCount, error) => failureCount < 1 && !isFinalClientError(error),
      refetchOnWindowFocus: false,
      // Several components on one page often read the same key, and a quick back-navigation used to
      // refetch everything on the page. Mutations and live events invalidate what they change, and
      // invalidation ignores staleTime; a query that must refetch on every mount says so itself.
      staleTime: 60_000,
      // Release inactive route caches sooner than TanStack Query's 5-minute default to cap heap
      // growth across multi-page sessions.
      gcTime: 90_000,
      ...(withWorker && { networkMode: 'offlineFirst' as const }),
    },
    mutations: withWorker ? { networkMode: 'always' } : {},
  },
  // Background refetches fail silently by design: a toast on every poll while the API is down
  // would bury the app. Only surface a query error when there's no data to fall back on, and not
  // when a list already shows it in place with Retry (ListError).
  // Offline, every read the device holds no copy of fails the same way, and polls repeat it; the
  // offline banner already says so, and the page shows its own empty state. Actions still toast.
  queryCache: new QueryCache({
    onError: (error, query) => {
      if (query.state.data === undefined && !isOfflineUnavailable(error)) {
        reportUnlessShownInline(error, () => reportError(error, query.meta))
      }
    },
  }),
  mutationCache: new MutationCache({
    onError: (error, _vars, _ctx, mutation) => reportError(error, mutation.meta),
  }),
})

// Only hold the view transition capture for hero/primary queries that have no data yet; secondary
// below-the-fold rails and panels stream in without freezing the previous page on screen.
holdCaptureWhile(
  () =>
    queryClient.isFetching({
      predicate: (q) =>
        q.state.data === undefined &&
        q.getObserversCount() > 0 &&
        Boolean(q.meta?.transitionCritical),
    }) > 0,
  (onChange) => queryClient.getQueryCache().subscribe(onChange),
)

nameSeriesWith(
  (id) =>
    (
      queryClient.getQueryData<SeriesDto>(seriesDetailKey(id)) ??
      queryClient.getQueryData<SeriesDto[]>(SERIES_LIST_KEY)?.find((s) => s.id === id)
    )?.displayTitle,
)

if (import.meta.env.PROD) {
  registerServiceWorker(() => {
    const me = queryClient.getQueryData<Me | null>(ME_QUERY_KEY)
    return me === undefined ? undefined : (me?.id ?? null)
  })
}

// Start consuming the preloaded bootstrap, route bundle, and active route chunk alongside locale
// loading so direct-entry pages (and "/" redirects) render synchronously with warm data on the
// first commit without an extra sequential preload hop. Bounded so a slow network never stalls paint.
let signedOut = false
try {
  signedOut = localStorage.getItem('maki-signed-in') === '0'
} catch {}
const initialRoutePath =
  window.location.pathname === '/'
    ? signedOut
      ? null
      : (readRememberedStartPageTarget() ?? '/home')
    : window.location.pathname
const bootPromise = hydratePreloadedBoot(queryClient)
const routePromise = initialRoutePath
  ? Promise.race([
      preloadRouteAsync(initialRoutePath).catch(() => {}),
      new Promise<void>((r) => setTimeout(r, 250)),
    ])
  : Promise.resolve()

// Awaited before the first render rather than loaded in an effect: a catalogue that arrives after
// mount means the app paints once in English and then swaps, which is worse than one chunk fetch on
// a cold cache. Top-level await is fine here, main.tsx is an ES module.
// A failed chunk fetch must not leave a blank page: fall back to English, then to no catalogue.
try {
  await Promise.all([loadLocale(resolveInitialLocale()), bootPromise, routePromise])
} catch (err) {
  console.error('Failed to load the locale catalogue, falling back to English', err)
  try {
    await Promise.all([loadLocale('en'), bootPromise, routePromise])
  } catch (enErr) {
    console.error('Failed to load the English catalogue', enErr)
    i18n.loadAndActivate({ locale: 'en', messages: {} })
    await Promise.all([bootPromise, routePromise])
  }
}

// If landing on "/" and bootstrap already hydrated ui + metadata settings, resolve the start page
// before mounting React so we skip the extra StartPageRedirect mount-and-redirect commit.
if (window.location.pathname === '/') {
  const ui = queryClient.getQueryData<UiSettings>(['settings', 'ui'])
  const meta = queryClient.getQueryData<MetadataSettings>(['settings', 'metadata'])
  const me = queryClient.getQueryData<Me | null>(ME_QUERY_KEY)
  if (me && ui && (ui.startPage !== 'discover' || meta !== undefined)) {
    const target = resolveStartPageTarget(ui, isDiscoverAvailable(meta))
    rememberStartPageTarget(target)
    appHistory.replace(target)
    await Promise.race([
      preloadRouteAsync(target).catch(() => {}),
      new Promise<void>((r) => setTimeout(r, 250)),
    ])
  }
}

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <AppI18nProvider>
      <AppThemeProvider>
        {/* Sonner's layer sits above every modal. The Discover detail modal sits at 1000 and the
            fullscreen "Show more" modal above that, and a toast raised by an action inside one of
            them once rendered behind it: the action worked, said so, and the reader saw nothing. */}
        <AppToaster />
        <QueryClientProvider client={queryClient}>
          <HistoryRouter history={appHistory}>
            <PageTransitionCommit />
            <App />
          </HistoryRouter>
        </QueryClientProvider>
      </AppThemeProvider>
    </AppI18nProvider>
  </StrictMode>,
)

// The static mark in index.html. If it never became visible (a fast load) it just goes; otherwise it
// fades out while the app fades in. The opacity is read before the first commit paints.
const bootShell = document.getElementById('boot-shell')
if (bootShell) {
  const wasVisible = Number(getComputedStyle(bootShell).opacity) > 0
  if (!wasVisible) bootShell.remove()
  else {
    const root = document.documentElement
    bootShell.style.opacity = getComputedStyle(bootShell).opacity
    root.classList.add('boot-reveal')
    requestAnimationFrame(() => {
      bootShell.style.opacity = ''
      bootShell.dataset.done = ''
    })
    setTimeout(() => {
      bootShell.remove()
      root.classList.remove('boot-reveal')
    }, 260)
  }
}
