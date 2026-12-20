import type { Decorator, Preview } from '@storybook/react-vite'
import { mswLoader } from 'msw-storybook-addon/csf3'
import { configure } from 'storybook/test'
import { notifications } from '../src/lib/toast'
import { reloadA11yPrefs } from '../src/lib/a11yPrefs'
import { resetSeriesPageWidths } from '../src/pages/reader/pageWidth'
import '@mantine/core/styles.css'
import '../src/theme.css'
import '../src/styles/activity.css'
import '../src/styles/discover.css'
import '../src/styles/hero-views.css'
import '../src/styles/home.css'
import '../src/styles/library.css'
import '../src/styles/scrobble.css'
import '../src/styles/series.css'
import '../src/styles/stats.css'
import '../src/styles/taste.css'
import '../src/lib/tabIndicator'
const isVitestBrowser = Boolean((globalThis as { __vitest_browser__?: boolean }).__vitest_browser__)
if (!isVitestBrowser) { void import('@fontsource-variable/onest'); void import('@fontsource-variable/bricolage-grotesque/opsz.css') }
import { ACCENTS, BACKGROUNDS, DEFAULT_ACCENT, DEFAULT_BACKGROUND } from '../src/theme-context'
import { loadFullLocale, SUPPORTED_LOCALES, type LocaleCode } from '../src/i18n'
import { mountDefaultMantineStyles, StoryProviders } from './StoryProviders'
import { getInitialize } from '../src/api/client'
import type { MemoryRouterProps } from 'react-router-dom'
import { NOW, readerMe, signedInAs } from './mocks/api'
import { defaultHandlers, unmockedRequests } from './mocks'
import { resetSettingsMockState } from './mocks/settings'
import { resetDiscoverMockState } from './mocks/discover'

declare module 'storybook/internal/csf' {
  interface Parameters {
    router?: { path?: string; initialEntries?: MemoryRouterProps['initialEntries'] }; auth?: 'admin' | 'reader' | 'signedOut';
    allowUnmocked?: boolean; realMotion?: boolean;
  }
}

function shiftClock(to: Date) {
  const Real = Date
  const offset = to.getTime() - Real.now()
  class ShiftedDate extends Real {
    constructor(...args: unknown[]) {
      if (args.length === 0) super(Real.now() + offset)
      else super(...(args as [number]))
    }
    static now() { return Real.now() + offset }
  }
  globalThis.Date = ShiftedDate as DateConstructor
}
shiftClock(NOW)
if (navigator.webdriver) {
  configure({ asyncUtilTimeout: 5000 })
  const style = document.createElement('style')
  style.textContent = '*,*::before,*::after{animation-duration:0s!important;animation-delay:0s!important;transition-duration:0s!important;transition-delay:0s!important}'
  document.head.appendChild(style)
}

function resetBrowserState() {
  for (const storage of [localStorage, sessionStorage]) {
    try {
      for (const key of Object.keys(storage)) if (!/storybook/i.test(key)) storage.removeItem(key)
    } catch {
    }
  }
  notifications.clean()
  for (const node of document.querySelectorAll('body > .sr-live')) node.remove()
  reloadA11yPrefs()
  resetSeriesPageWidths()
  resetSettingsMockState()
  resetDiscoverMockState()
}
const withProviders: Decorator = (Story, { globals, parameters }) => {
  try { localStorage.setItem('maki-background', globals.background); localStorage.setItem('maki-accent', globals.accent) } catch {
  }
  return <StoryProviders key={`${globals.background}-${globals.accent}-${globals.locale}`} router={parameters.router} realMotion={parameters.realMotion}> <Story /> </StoryProviders>
}
const preview: Preview = {
  decorators: [withProviders],
  loaders: [
    mswLoader(async () => {
      const { setupWorker } = await import('msw/browser')
      const swDesc = Object.getOwnPropertyDescriptor(Navigator.prototype, 'serviceWorker')
      if (navigator.webdriver) { delete (Navigator.prototype as { serviceWorker?: unknown }).serviceWorker } else if ('serviceWorker' in navigator) {
        const sw = navigator.serviceWorker
        try {
          await sw.register('/mockServiceWorker.js')
          if (!sw.controller) { await Promise.race([new Promise((resolve) => sw.addEventListener('controllerchange', resolve, { once: true })), new Promise((resolve) => setTimeout(resolve, 5000))]) }
        } catch (error) { console.warn('[msw] Service Worker unavailable, mocking in the page instead.', error); delete (Navigator.prototype as { serviceWorker?: unknown }).serviceWorker }
      }
      const worker = setupWorker(...defaultHandlers)
      await worker.start({ quiet: true, onUnhandledRequest: 'bypass' })
      if (navigator.webdriver && swDesc) { Object.defineProperty(Navigator.prototype, 'serviceWorker', swDesc) }
      if (navigator.webdriver) { mountDefaultMantineStyles(); await getInitialize().catch(() => {}) }
      return worker
    }),
    (() => {
      let loadedLocale: LocaleCode | null = null
      return async ({ globals }: { globals: Record<string, unknown> }) => {
        const locale = globals.locale as LocaleCode
        if (loadedLocale !== locale) { await loadFullLocale(locale); loadedLocale = locale }
        return {}
      }
    })(),
  ],
  async beforeEach({ msw, parameters }) {
    unmockedRequests.length = 0
    resetBrowserState()
    if (parameters.auth === 'reader') msw.use(signedInAs(readerMe))
    else if (parameters.auth === 'signedOut') msw.use(signedInAs(null))
  },
  async afterEach({ parameters }) {
    if (parameters.allowUnmocked || unmockedRequests.length === 0) return
    const missing = [...new Set(unmockedRequests)]
    unmockedRequests.length = 0
    throw new Error(`Requests with no MSW handler (add them under .storybook/mocks):\n  ${missing.join('\n  ')}`)
  },
  initialGlobals: { background: DEFAULT_BACKGROUND, accent: DEFAULT_ACCENT, locale: 'en' },
  globalTypes: {
    background: {
      description: 'Background',
      toolbar: { icon: 'contrast', items: BACKGROUNDS.filter((b) => b.id !== 'system').map((b) => ({ value: b.id, title: b.label.message ?? b.id })), dynamicTitle: true },
    },
    accent: { description: 'Accent', toolbar: { icon: 'paintbrush', items: ACCENTS.map((a) => ({ value: a.id, title: a.label.message ?? a.id })), dynamicTitle: true } },
    locale: { description: 'Language', toolbar: { icon: 'globe', items: SUPPORTED_LOCALES.map((l) => ({ value: l.code, title: l.label })), dynamicTitle: true } },
  },
  parameters: {
    controls: {
      matchers: {
        color: /(background|color)$/i, date: /Date$/i,
      },
    },
    a11y: {
      // 'todo' - show a11y violations in the test UI only
      // Standalone `vitest run` (`VITEST_STORYBOOK === 'false'`) discards 'todo' reports after
      // running axe-core on every story, so skip it there while keeping 'todo' in the Storybook UI.
      test: import.meta.env.VITEST_STORYBOOK === 'false' ? 'off' : 'todo',
    },
  },
}

export default preview
