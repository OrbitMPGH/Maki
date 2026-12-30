import { useEffect, useRef } from 'react'
import { useLingui } from '@lingui/react/macro'
import type { ActivityStats } from '../../../api/hooks'
import { SectionHeader } from '../../../components/ui/SectionHeader'
import { IconHistory } from '../../../lib/icons'
import { goToOnPage } from '../../../lib/pageScroll'
import { ActivityFeed } from '../ActivityFeed'

/**
 * What was finished, added, removed and dropped in the window. `asked` counts the presses on the
 * Finished figure: each one opens the feed on what it counts and goes there.
 */
export function ReadingFeed({ activity, asked }: { activity: ActivityStats; asked: number }) {
  const { t } = useLingui()
  const feedRef = useRef<HTMLDivElement>(null)
  useEffect(() => {
    if (asked > 0 && feedRef.current) goToOnPage(feedRef.current)
  }, [asked])

  if (activity.finished.length + activity.added.length + activity.removed.length + activity.dropped.length === 0) {
    return null
  }
  return (
    <div ref={feedRef} className="stats-feed-section">
      <SectionHeader icon={IconHistory} title={t`Activity feed`} />
      <ActivityFeed key={asked} stats={activity} finishedOnly={asked > 0} />
    </div>
  )
}
