import './components/ui/confirmEscape'
import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { AppToaster, notifications } from './lib/toast'
import { MutationCache, QueryCache, QueryClient, QueryClientProvider, notifyManager } from '@tanstack/react-query'
import { unstable_HistoryRouter as HistoryRouter } from 'react-router-dom'
import '@mantine/core/styles.css'
import '@fontsource-variable/onest'
import '@fontsource-variable/bricolage-grotesque'
import './theme.css'
import './lib/pageScroll'
import './lib/pageScrolling'
import './lib/coverFallback'
import './lib/scrollFades'
import './lib/tabIndicator'
import { appHistory, holdCaptureWhile, PageTransitionCommit } from './lib/pageTransition'
import { preloadRouteAsync, reloadForChunkError } from './lib/routePreload'
import { AppThemeProvider } from './theme-context'
import { AppI18nProvider } from './i18n-context'
import { i18n, loadLocale, resolveInitialLocale } from './i18n'
import App from './App.tsx'
import { ApiError, isOfflineUnavailable, UnauthorizedError } from './api/client'
import { hydratePreloadedBoot } from './api/bundles'
import type { MetadataSettings, UiSettings } from './api/hooks'
import { isDiscoverAvailable, rememberStartPageTarget, resolveStartPageTarget } from './lib/startPage'
import { ME_QUERY_KEY, type Me } from './api/auth'
import { syncSkeletonPulses } from './lib/skeletonSync'
import { reportUnlessShownInline } from './lib/inlineErrors'
import { pwaSupported, registerServiceWorker } from './lib/pwa/serviceWorker'

syncSkeletonPulses()
notifyManager.setScheduler(queueMicrotask)
window.addEventListener('vite:preloadError', (event) => { if (reloadForChunkError()) event.preventDefault() })
const recentErrorToasts = new Map<string, number>()
const ERROR_TOAST_DEDUPE_MS = 3000

function reportError(error: unknown, meta?: Record<string, unknown>) {
  if (meta?.silent) return
  if (meta?.inlineNotFound && error instanceof ApiError && error.status === 404) return
  if (Array.isArray(meta?.silentCodes) && error instanceof ApiError && meta.silentCodes.includes(error.code)) return
  const message = typeof meta?.errorMessage === 'string' && !isOfflineUnavailable(error) ? meta.errorMessage : error instanceof Error ? error.message : String(error)
  const now = Date.now()
  const last = recentErrorToasts.get(message)
  if (last !== undefined && now - last < ERROR_TOAST_DEDUPE_MS) return
  recentErrorToasts.set(message, now)
  notifications.show({ message, color: 'var(--danger)' })
}

function isFinalClientError(error: unknown): boolean {
  if (error instanceof UnauthorizedError) return true
  if (isOfflineUnavailable(error)) return true
  if (!(error instanceof ApiError)) return false
  return error.status >= 400 && error.status < 500 && error.status !== 408 && error.status !== 429
}
const withWorker = pwaSupported()
const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      retry: (failureCount, error) => failureCount < 1 && !isFinalClientError(error), refetchOnWindowFocus: false, staleTime: 60_000,
      gcTime: 90_000, ...(withWorker && { networkMode: 'offlineFirst' as const }),
    },
    mutations: withWorker ? { networkMode: 'always' } : {},
  },
  queryCache: new QueryCache({
    onError: (error, query) => { if (query.state.data === undefined && !isOfflineUnavailable(error)) { reportUnlessShownInline(error, () => reportError(error, query.meta)) } },
  }),
  mutationCache: new MutationCache({ onError: (error, _vars, _ctx, mutation) => reportError(error, mutation.meta) }),
})
holdCaptureWhile(
  () => queryClient.isFetching({ predicate: (q) => q.state.data === undefined && q.getObserversCount() > 0 && Boolean(q.meta?.transitionCritical) }) > 0,
  (onChange) => queryClient.getQueryCache().subscribe(onChange),
)
if (import.meta.env.PROD) {
  registerServiceWorker(() => { const me = queryClient.getQueryData<Me | null>(ME_QUERY_KEY); return me === undefined ? undefined : (me?.id ?? null) })
}
const bootPromise = hydratePreloadedBoot(queryClient)
const routePromise = Promise.race([preloadRouteAsync(window.location.pathname).catch(() => {}), new Promise<void>((r) => setTimeout(r, 250))])
try { await Promise.all([loadLocale(resolveInitialLocale()), bootPromise, routePromise]) } catch (err) {
  console.error('Failed to load the locale catalogue, falling back to English', err)
  try { await Promise.all([loadLocale('en'), bootPromise, routePromise]) } catch (enErr) {
    console.error('Failed to load the English catalogue', enErr)
    i18n.loadAndActivate({ locale: 'en', messages: {} })
    await Promise.all([bootPromise, routePromise])
  }
}
if (window.location.pathname === '/') {
  const ui = queryClient.getQueryData<UiSettings>(['settings', 'ui'])
  const meta = queryClient.getQueryData<MetadataSettings>(['settings', 'metadata'])
  const me = queryClient.getQueryData<Me | null>(ME_QUERY_KEY)
  if (me && ui && (ui.startPage !== 'discover' || meta !== undefined)) {
    const target = resolveStartPageTarget(ui, isDiscoverAvailable(meta))
    rememberStartPageTarget(target)
    appHistory.replace(target)
    await Promise.race([preloadRouteAsync(target).catch(() => {}), new Promise<void>((r) => setTimeout(r, 250))])
  }
}
createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <AppI18nProvider>
      <AppThemeProvider>
        <AppToaster />
        <QueryClientProvider client={queryClient}><HistoryRouter history={appHistory}> <PageTransitionCommit /> <App /> </HistoryRouter></QueryClientProvider>
      </AppThemeProvider>
    </AppI18nProvider>
  </StrictMode>,
)
const bootShell = document.getElementById('boot-shell')
if (bootShell) {
  const wasVisible = Number(getComputedStyle(bootShell).opacity) > 0
  if (!wasVisible) bootShell.remove()
  else {
    const root = document.documentElement
    bootShell.style.opacity = getComputedStyle(bootShell).opacity
    root.classList.add('boot-reveal')
    requestAnimationFrame(() => { bootShell.style.opacity = ''; bootShell.dataset.done = '' })
    setTimeout(() => { bootShell.remove(); root.classList.remove('boot-reveal') }, 260)
  }
}
