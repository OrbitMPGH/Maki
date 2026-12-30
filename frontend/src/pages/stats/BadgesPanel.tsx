import { useState } from 'react'
import { Trans } from '@lingui/react/macro'
import { useAuth } from '../../auth/AuthProvider'
import type { Achievement } from '../../api/hooks'
import { LazyOverlay } from '../../components/LazyOverlay'
import { Panel } from '../../components/ui/Panel'
import { PanelTitle } from '../../components/ui/PanelTitle'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { formatNumber } from '../../format'
import { IconBooks, IconLock, IconTrophy } from '../../lib/icons'
import { retryableLazy } from '../../lib/retryableLazy'
import { AchievementGrid } from './AchievementGrid'
import { BadgeGlyph } from './AchievementBadge'
import { BadgeSlice } from './BadgeSlice'
import { badgeRing, closestBadges, onOneDay, toNextTier } from './badges'

const BadgeWindow = retryableLazy(() => import('./BadgeWindow'))

/** Said plainly: these count what is on disk, and on an instance with several readers everybody has the same. */
export function LibraryBadgesNote() {
  const { singleUser } = useAuth()
  return singleUser ? (
    <Trans>Earned by the library itself, not by your reading.</Trans>
  ) : (
    <Trans>Earned by the library itself, so everyone on this instance shares them.</Trans>
  )
}

/** The badges nearest to their next tier, the ones somebody has, and in one line the ones still to get. */
export function BadgesPanel({ achievements }: { achievements: Achievement[] }) {
  const [open, setOpen] = useState<string | null>(null)
  const [last, setLast] = useState<string | null>(null)
  if (open && open !== last) setLast(open)

  const earned = achievements.filter((a) => a.tier > 0)
  const missing = achievements.filter((a) => a.tier === 0)
  const reader = earned.filter((a) => a.track === 'Reader')
  const library = earned.filter((a) => a.track === 'Library')
  const closest = closestBadges(achievements, 3)
  const monthOnly = onOneDay(earned.map((a) => a.unlockedAt))
  const shown = achievements.find((a) => a.key === (open ?? last))
  const have = formatNumber(earned.length)
  const total = formatNumber(achievements.length)

  return (
    <Panel p="md">
      <div className="badge-head panel-title-row">
        <PanelTitle icon={IconTrophy}>
          <Trans>Badges</Trans>
        </PanelTitle>
        <span className="badge-count tnum">
          <Trans>
            {have} of {total} earned
          </Trans>
        </span>
      </div>

      {closest.length > 0 && (
        <ul className="badge-near">
          {closest.map((a) => (
            <li key={a.key}>
              <button type="button" className="badge-near-card" onClick={() => setOpen(a.key)}>
                <BadgeSlice icon={a.icon} tier={a.tier} earned={a.tier > 0} ring={badgeRing(a)} size={56} />
                <span className="badge-near-text">
                  <span className="badge-name">{a.name}</span>
                  <span className="badge-sub">{toNextTier(a)}</span>
                  <ProgressBar kind={a.track === 'Library' ? 'disk' : 'read'} value={a.value} max={a.nextThreshold ?? 1} />
                </span>
              </button>
            </li>
          ))}
        </ul>
      )}

      {reader.length > 0 && <AchievementGrid achievements={reader} monthOnly={monthOnly} onOpen={setOpen} />}
      {library.length > 0 && (
        <section className="badge-library">
          <PanelTitle icon={IconBooks} order={4}>
            <Trans>The library</Trans>
          </PanelTitle>
          <p className="badge-note panel-title-note">
            <LibraryBadgesNote />
          </p>
          <AchievementGrid achievements={library} monthOnly={monthOnly} onOpen={setOpen} />
        </section>
      )}

      {missing.length > 0 && (
        <div className="badge-missing">
          <span className="badge-missing-label">
            <IconLock size={16} aria-hidden />
            <Trans>Not yet</Trans>
          </span>
          <ul>
            {missing.map((a) => (
              <li key={a.key}>
                <button type="button" onClick={() => setOpen(a.key)}>
                  <BadgeGlyph icon={a.icon} size={16} />
                  <b>{a.name}</b>
                  <span>{a.description}</span>
                </button>
              </li>
            ))}
          </ul>
        </div>
      )}

      <LazyOverlay
        open={open !== null}
        onFailed={() => {
          BadgeWindow.reset()
          setOpen(null)
        }}
      >
        {(committed, onExited) =>
          shown && (
            <BadgeWindow
              achievement={shown}
              opened={open !== null && committed}
              onClose={() => setOpen(null)}
              onExited={onExited}
            />
          )
        }
      </LazyOverlay>
    </Panel>
  )
}
