import { describe, expect, it } from 'vitest'
import { OFFLINE_ROUTE } from '../../../vite/offline-routes'

describe('OFFLINE_ROUTE precache matcher', () => {
  it('matches all offline-reachable reader and series lazy chunks on POSIX and Windows paths', () => {
    const required = [
      'src/pages/HomePage.tsx',
      'src/pages/LibraryPage.tsx',
      'src/pages/series/SeriesDetailPage.tsx',
      'src/pages/series/SeriesInlineWindows.tsx',
      'src/pages/reader/ReaderPage.tsx',
      'src/pages/reader/ReaderSettings.tsx',
      'src/pages/reader/ReaderChapterEnd.tsx',
      'src/components/SeriesFilesSection.tsx',
      'src/components/series/SeriesActionsMenu.tsx',
      'src/components/series/RatingPanel.tsx',
      'src/components/series/LastPagesEnlarged.tsx',
    ]
    for (const rel of required) {
      expect(OFFLINE_ROUTE.test(`/repo/frontend/${rel}`), `POSIX ${rel}`).toBe(true)
      expect(OFFLINE_ROUTE.test(`X:\\repo\\frontend\\${rel.replaceAll('/', '\\')}`), `Windows ${rel}`).toBe(true)
    }
  })

  it('excludes online-only routes and modals', () => {
    const excluded = [
      'src/pages/SettingsPage.tsx',
      'src/pages/DiscoverPage.tsx',
      'src/pages/StatsPage.tsx',
      'src/components/SourceLinkModal.tsx',
      'src/components/ImportReviewModal.tsx',
    ]
    for (const rel of excluded) {
      expect(OFFLINE_ROUTE.test(`/repo/frontend/${rel}`), rel).toBe(false)
    }
  })
})
