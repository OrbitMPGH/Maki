import { Suspense } from 'react'
import { SkeletonRows } from '../../components/ui/ListState'
import { LazySeriesFilesSection } from './shared'
import type { SeriesPage } from './useSeriesPage'
import type { SeriesWindowsState } from './useSeriesWindows'

export function FilesTab({ page, windows }: { page: SeriesPage; windows: SeriesWindowsState }) {
  const { seriesId, canChangeFolder } = page
  return (
    <div className="series-detail-files">
      <Suspense fallback={<SkeletonRows rows={5} />}>
        <LazySeriesFilesSection
          key={seriesId}
          seriesId={seriesId}
          onChangeFolder={canChangeFolder ? () => windows.open('move') : undefined}
        />
      </Suspense>
    </div>
  )
}
