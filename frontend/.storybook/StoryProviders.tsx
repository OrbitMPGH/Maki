import { useState, type ReactNode } from 'react'
import { flushSync } from 'react-dom'
import { createRoot } from 'react-dom/client'
import { MantineProvider } from '@mantine/core'
import { AppToaster, notifications } from '../src/lib/toast'
import { MutationCache, QueryCache, QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, type MemoryRouterProps, Route, Routes } from 'react-router-dom'
import { ApiError } from '../src/api/client'
import { reportUnlessShownInline } from '../src/lib/inlineErrors'
import { AppThemeProvider, DEFAULT_ACCENT, DEFAULT_BACKGROUND } from '../src/theme-context'
import { accents, createAppTheme, cssVariablesResolver, groundRamp } from '../src/theme'
import { AppI18nProvider } from '../src/i18n-context'
import { AuthProvider } from '../src/auth/AuthProvider'
import { NavHistoryProvider } from '../src/lib/navHistory'
import { DocumentTitleProvider } from '../src/lib/documentTitle'
import { TipLayer } from '../src/components/ui/TipLayer'

let persistedStyleKey: string | undefined

export function mountDefaultMantineStyles() {
  if (persistedStyleKey) return
  const host = document.createElement('div')
  host.id = 'maki-story-mantine-styles'
  host.hidden = true
  document.body.appendChild(host)
  const theme = createAppTheme(accents[DEFAULT_ACCENT], 'dark', groundRamp(DEFAULT_BACKGROUND, accents[DEFAULT_ACCENT]), {
    close: 'Close', firstPage: 'First page', previousPage: 'Previous page', nextPage: 'Next page', lastPage: 'Last page', showPassword: 'Show password',
  })
  flushSync(() => { createRoot(host).render(<MantineProvider theme={theme} defaultColorScheme="dark" forceColorScheme="dark" cssVariablesResolver={cssVariablesResolver}>{null}</MantineProvider>) })
  persistedStyleKey = `${DEFAULT_ACCENT}|${DEFAULT_BACKGROUND}|dark`
}

function reportError(error: unknown, meta?: Record<string, unknown>) {
  if (meta?.silent) return
  if (meta?.inlineNotFound && error instanceof ApiError && error.status === 404) return
  if (Array.isArray(meta?.silentCodes) && error instanceof ApiError && meta.silentCodes.includes(error.code)) return
  const message = typeof meta?.errorMessage === 'string' ? meta.errorMessage : error instanceof Error ? error.message : String(error)
  notifications.show({ message, color: 'var(--danger)' })
}

export function StoryProviders({ children, router, realMotion }:  { children: ReactNode; router?: { path?: string; initialEntries?: MemoryRouterProps['initialEntries'] }; realMotion?: boolean }) {
  const [client] = useState(
    () =>
      new QueryClient({
        defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
        queryCache: new QueryCache({ onError: (error, query) => { if (query.state.data === undefined) reportUnlessShownInline(error, () => reportError(error, query.meta)) } }),
        mutationCache: new MutationCache({ onError: (error, _v, _c, mutation) => reportError(error, mutation.meta) }),
      }),
  )
  const content = router?.path ? (<Routes> <Route path={router.path} element={children} /> </Routes>) : (children)
  const respectReducedMotion = !realMotion && navigator.webdriver
  return (
    <AppI18nProvider>
      <AppThemeProvider skipStylesWhenKey={persistedStyleKey} respectReducedMotion={respectReducedMotion}>
        <AppToaster />
        <QueryClientProvider client={client}>
          <MemoryRouter initialEntries={router?.initialEntries ?? (router?.path ? [router.path] : ['/'])}>
            <AuthProvider><NavHistoryProvider> <DocumentTitleProvider>{content}</DocumentTitleProvider> <TipLayer /> </NavHistoryProvider></AuthProvider>
          </MemoryRouter>
        </QueryClientProvider>
      </AppThemeProvider>
    </AppI18nProvider>
  )
}
