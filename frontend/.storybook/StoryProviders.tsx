import { useEffect, useRef, useState, type ReactNode } from 'react'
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

// Mount Mantine's default CSS variables and responsive classes once per Vitest worker page so
// stories using the default theme do not insert and tear down two <style> tags on every story.
export function mountDefaultMantineStyles() {
  if (persistedStyleKey) return
  const host = document.createElement('div')
  host.id = 'maki-story-mantine-styles'
  host.hidden = true
  document.body.appendChild(host)
  const theme = createAppTheme(accents[DEFAULT_ACCENT], 'dark', groundRamp(DEFAULT_BACKGROUND, accents[DEFAULT_ACCENT]), {
    close: 'Close',
    firstPage: 'First page',
    previousPage: 'Previous page',
    nextPage: 'Next page',
    lastPage: 'Last page',
    showPassword: 'Show password',
  })
  flushSync(() => {
    createRoot(host).render(
      <MantineProvider
        theme={theme}
        defaultColorScheme="dark"
        forceColorScheme="dark"
        cssVariablesResolver={cssVariablesResolver}
      >
        {null}
      </MantineProvider>,
    )
  })
  persistedStyleKey = `${DEFAULT_ACCENT}|${DEFAULT_BACKGROUND}|dark`
}

function reportError(error: unknown, meta?: Record<string, unknown>) {
  if (meta?.silent) return
  if (meta?.inlineNotFound && error instanceof ApiError && error.status === 404) return
  if (Array.isArray(meta?.silentCodes) && error instanceof ApiError && meta.silentCodes.includes(error.code)) return
  const message =
    typeof meta?.errorMessage === 'string' ? meta.errorMessage : error instanceof Error ? error.message : String(error)
  notifications.show({ message, color: 'var(--danger)' })
}

export function StoryProviders({
  children,
  router,
  realMotion,
}: {
  children: ReactNode
  router?: { path?: string; initialEntries?: MemoryRouterProps['initialEntries'] }
  realMotion?: boolean
}) {
  // An error report waits for an inline claim, so it can come due after the story has ended. Its toast
  // would show in the next story and take that story's first Tab.
  const mounted = useRef(true)
  useEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
    }
  }, [])
  const report = (error: unknown, meta?: Record<string, unknown>) => {
    if (mounted.current) reportError(error, meta)
  }
  const [client] = useState(
    () =>
      new QueryClient({
        defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
        // The same failure toasts main.tsx raises, minus its dedupe, so error stories look like the app.
        queryCache: new QueryCache({
          onError: (error, query) => {
            if (query.state.data === undefined) reportUnlessShownInline(error, () => report(error, query.meta))
          },
        }),
        mutationCache: new MutationCache({ onError: (error, _v, _c, mutation) => report(error, mutation.meta) }),
      }),
  )
  const content = router?.path ? (
    <Routes>
      <Route path={router.path} element={children} />
    </Routes>
  ) : (
    children
  )
  // Mantine's Transition waits two animation frames plus its duration before a modal, drawer or menu
  // counts as entered, and under a loaded test run `toBeVisible` lands in between. With reduced motion
  // respected it goes straight to entered. Only under the runner (vitest.config emulates
  // `reducedMotion: 'reduce'`); the interactive Storybook animates like the app.
  const respectReducedMotion = !realMotion && navigator.webdriver
  // Same order as main.tsx and App.tsx, so hooks find every context they would in the app.
  return (
    <AppI18nProvider>
      <AppThemeProvider skipStylesWhenKey={persistedStyleKey} respectReducedMotion={respectReducedMotion}>
        <AppToaster />
        <QueryClientProvider client={client}>
          <MemoryRouter initialEntries={router?.initialEntries ?? (router?.path ? [router.path] : ['/'])}>
            <AuthProvider>
              <NavHistoryProvider>
                <DocumentTitleProvider>{content}</DocumentTitleProvider>
                <TipLayer />
              </NavHistoryProvider>
            </AuthProvider>
          </MemoryRouter>
        </QueryClientProvider>
      </AppThemeProvider>
    </AppI18nProvider>
  )
}
