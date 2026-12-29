import type { Decorator, Preview } from '@storybook/react-vite'
import { mswLoader } from 'msw-storybook-addon/csf3'
import { delay, http } from 'msw'
import { configure } from 'storybook/test'
import { notifications } from '../src/lib/toast'
import { reloadA11yPrefs } from '../src/lib/a11yPrefs'
import { forgetAll } from '../src/lib/reflow'
import { resetSeriesPageWidths } from '../src/pages/reader/pageWidth'
import '@mantine/core/styles.css'
import '../src/theme.css'
import '../src/styles/discover-cards.css'
import '../src/styles/activity.css'
import '../src/styles/discover.css'
import '../src/styles/hero-views.css'
import '../src/styles/series-phone.css'
import '../src/styles/home.css'
import '../src/styles/library.css'
import '../src/styles/scrobble.css'
import '../src/styles/series.css'
import '../src/styles/stats.css'
import '../src/styles/taste.css'
import '../src/lib/tabIndicator'
const isVitestBrowser = Boolean((globalThis as { __vitest_browser__?: boolean }).__vitest_browser__)
if (!isVitestBrowser) {
  void import('@fontsource-variable/onest')
  void import('../src/fonts/bricolage-grotesque.css')
}
import { ACCENTS, BACKGROUNDS, DEFAULT_ACCENT, DEFAULT_BACKGROUND } from '../src/theme-context'
import { loadFullLocale, SUPPORTED_LOCALES, type LocaleCode } from '../src/i18n'
import { mountDefaultMantineStyles, StoryProviders } from './StoryProviders'
import { getInitialize } from '../src/api/client'
import type { MemoryRouterProps } from 'react-router-dom'
import { NOW, readerMe, signedInAs } from './mocks/api'
import { defaultHandlers, unmockedRequests } from './mocks'
import { resetSettingsMockState } from './mocks/settings'
import { resetDiscoverMockState } from './mocks/discover'

/**
 * Story parameters this preview understands, on top of Storybook's own:
 *
 * - `router: { path?, initialEntries? }`: where the story sits. `path` is a route pattern
 *   (`/series/:id`) so `useParams` works; `initialEntries` is the URL it starts on.
 * - `auth: 'admin' | 'reader' | 'signedOut'`: who `/auth/me` says is signed in. Default admin.
 * - `msw: [...handlers]`: per-story overrides; they win over the defaults in `mocks/`.
 * - `allowUnmocked: true`: don't fail the story when a request reached no handler.
 * - `realMotion: true`: keep Mantine's transitions under the test runner (see StoryProviders).
 */
declare module 'storybook/internal/csf' {
  interface Parameters {
    router?: { path?: string; initialEntries?: MemoryRouterProps['initialEntries'] }
    auth?: 'admin' | 'reader' | 'signedOut'
    allowUnmocked?: boolean
    realMotion?: boolean
  }
}

// Every story runs on the same date, so relative times, streaks and "new this week" stay put. The
// clock still ticks (timers, durations and animations need it to); it just starts at NOW.
function shiftClock(to: Date) {
  const Real = Date
  const offset = to.getTime() - Real.now()
  class ShiftedDate extends Real {
    constructor(...args: unknown[]) {
      if (args.length === 0) super(Real.now() + offset)
      else super(...(args as [number]))
    }
    static now() {
      return Real.now() + offset
    }
  }
  globalThis.Date = ShiftedDate as DateConstructor
}
shiftClock(NOW)

// Under the test runner, entrance animations (`.auth-panel` fades in from opacity 0) make
// `toBeVisible` race the keyframes. A browser person keeps the motion; Playwright gets none.
if (navigator.webdriver) {
  // Admin-only UI waits on /initialize.json, then /auth/me, then its own query. On a CI runner that
  // chain outlasts findBy's default second.
  configure({ asyncUtilTimeout: 5000 })
  const style = document.createElement('style')
  style.textContent =
    // The id outranks theme.css, which gives the fades their time back under reduced motion.
    ':is(*,#still),:is(*,#still)::before,:is(*,#still)::after{animation-duration:0s!important;animation-delay:0s!important;transition-duration:0s!important;transition-delay:0s!important}'
  document.head.appendChild(style)
}

// Pages keep filters, search text and view modes in sessionStorage (`usePageState`) and localStorage,
// and Mantine's toast store is module-wide, so without this a story starts where the previous one
// left off. Storybook's own UI state shares the origin and is kept.
function resetBrowserState() {
  for (const storage of [localStorage, sessionStorage]) {
    try {
      for (const key of Object.keys(storage)) if (!/storybook/i.test(key)) storage.removeItem(key)
    } catch {
      // Storage blocked: nothing to leak.
    }
  }
  notifications.clean()
  // lib/announce.ts keeps one live region on <body> with its last message, which a later story's
  // `getByRole('status')` would also find. It is made again on next use.
  for (const node of document.querySelectorAll('body > .sr-live')) node.remove()
  // The Accessibility choices live on the root element, which every story in a file shares.
  reloadA11yPrefs()
  // Reader page widths are cached per seriesId in a module-level Map across isolate: false stories.
  resetSeriesPageWidths()
  // An item a story took out still counts as leaving, and lib/slideTo.ts holds still for it.
  forgetAll()
  // The Needs you group opens by itself only at the top of the page.
  window.scrollTo(0, 0)
  resetSettingsMockState()
  resetDiscoverMockState()
}

// AppThemeProvider reads the choice from localStorage once on mount, so the toolbar writes it there
// and remounts the tree through `key`.
const withProviders: Decorator = (Story, { globals, parameters }) => {
  try {
    localStorage.setItem('maki-background', globals.background)
    localStorage.setItem('maki-accent', globals.accent)
  } catch {
    // Storage blocked: the defaults still render.
  }
  return (
    <StoryProviders
      key={`${globals.background}-${globals.accent}-${globals.locale}`}
      router={parameters.router}
      realMotion={parameters.realMotion}
    >
      <Story />
    </StoryProviders>
  )
}

// Mocked answers arrive within a millisecond. A toast shown from a `userEvent` click is drawn 4 ms later (the browser
// holds back timers set from a chain of timers), so an answer that updates that toast has to come after it. With no
// answer of their own, these leave the request to the next handler.
const waitFirst = async () => {
  await delay(10)
}
const slowWrites = [http.post('/api/*', waitFirst), http.put('/api/*', waitFirst), http.patch('/api/*', waitFirst), http.delete('/api/*', waitFirst)]

const preview: Preview = {
  decorators: [withProviders],
  loaders: [
    mswLoader(async () => {
      const { setupWorker } = await import('msw/browser')
      // A browser can have the Service Worker API and still refuse to register this one (the Claude
      // desktop app's pane does for some origins, with "An unknown error occurred when fetching the
      // script"). msw patches fetch and XHR in the page when the API is missing, so hide it before
      // msw looks. Probed up front because a failed `worker.start()` leaves WebSocket patched and
      // cannot be started again. Images never go through fetch; main.ts serves those.
      const swDesc = Object.getOwnPropertyDescriptor(Navigator.prototype, 'serviceWorker')
      if (navigator.webdriver) {
        // Under the test runner, intercept fetch/XHR in-page instead of funneling every page through
        // Service Worker IPC, then restore navigator.serviceWorker for PWA feature checks.
        delete (Navigator.prototype as { serviceWorker?: unknown }).serviceWorker
      } else if ('serviceWorker' in navigator) {
        const sw = navigator.serviceWorker
        try {
          await sw.register('/mockServiceWorker.js')
          // Wait for controllerchange so msw's first-install location.reload() does not fire mid-test.
          if (!sw.controller) {
            await Promise.race([
              new Promise((resolve) => sw.addEventListener('controllerchange', resolve, { once: true })),
              new Promise((resolve) => setTimeout(resolve, 5000)),
            ])
          }
        } catch (error) {
          console.warn('[msw] Service Worker unavailable, mocking in the page instead.', error)
          delete (Navigator.prototype as { serviceWorker?: unknown }).serviceWorker
        }
      }
      // Initial handlers rather than `msw.use` in beforeEach: the loader resets to these before every
      // story and then applies `parameters.msw`, which therefore wins.
      const worker = setupWorker(...defaultHandlers)
      await worker.start({ quiet: true, onUnhandledRequest: 'bypass' })
      if (navigator.webdriver && swDesc) {
        Object.defineProperty(Navigator.prototype, 'serviceWorker', swDesc)
      }
      if (navigator.webdriver) {
        // Warm /initialize.json and persistent Mantine stylesheets once per worker page.
        mountDefaultMantineStyles()
        await getInitialize().catch(() => {})
      }
      return worker
    }),
    // main.tsx awaits the catalogue before the first render; without it every string renders as its id.
    (() => {
      let loadedLocale: LocaleCode | null = null
      return async ({ globals }: { globals: Record<string, unknown> }) => {
        const locale = globals.locale as LocaleCode
        if (loadedLocale !== locale) {
          await loadFullLocale(locale)
          loadedLocale = locale
        }
        return {}
      }
    })(),
  ],
  async beforeEach({ msw, parameters }) {
    unmockedRequests.length = 0
    resetBrowserState()
    // Admin comes from the default `/auth/me` handler, so a `signedInAs` in `parameters.msw` still wins.
    if (parameters.auth === 'reader') msw.use(signedInAs(readerMe))
    else if (parameters.auth === 'signedOut') msw.use(signedInAs(null))
    msw.use(...slowWrites)
  },
  async afterEach({ parameters }) {
    if (parameters.allowUnmocked || unmockedRequests.length === 0) return
    const missing = [...new Set(unmockedRequests)]
    unmockedRequests.length = 0
    throw new Error(`Requests with no MSW handler (add them under .storybook/mocks):\n  ${missing.join('\n  ')}`)
  },
  initialGlobals: {
    background: DEFAULT_BACKGROUND,
    accent: DEFAULT_ACCENT,
    locale: 'en',
  },
  globalTypes: {
    background: {
      description: 'Background',
      toolbar: {
        icon: 'contrast',
        items: BACKGROUNDS.filter((b) => b.id !== 'system').map((b) => ({ value: b.id, title: b.label.message ?? b.id })),
        dynamicTitle: true,
      },
    },
    accent: {
      description: 'Accent',
      toolbar: {
        icon: 'paintbrush',
        items: ACCENTS.map((a) => ({ value: a.id, title: a.label.message ?? a.id })),
        dynamicTitle: true,
      },
    },
    locale: {
      description: 'Language',
      toolbar: {
        icon: 'globe',
        items: SUPPORTED_LOCALES.map((l) => ({ value: l.code, title: l.label })),
        dynamicTitle: true,
      },
    },
  },
  parameters: {
    controls: {
      matchers: {
        color: /(background|color)$/i,
        date: /Date$/i,
      },
    },
    a11y: {
      // 'todo' - show a11y violations in the test UI only
      // 'error' - fail CI on a11y violations
      // 'off' - skip a11y checks entirely
      // `test-storybook` and a standalone `vitest run` (`VITEST_STORYBOOK === 'false'`) discard 'todo'
      // reports after running axe-core on every story, so skip it there and keep 'todo' in the Storybook UI.
      test: import.meta.env.VITEST_STORYBOOK === 'false' ? 'off' : 'todo',
    },
  },
}

export default preview
