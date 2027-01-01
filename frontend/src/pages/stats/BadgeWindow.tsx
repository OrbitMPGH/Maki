import { Trans } from '@lingui/react/macro'
import type { Achievement } from '../../api/hooks'
import { Modal } from '../../components/ui/Modal'
import { ModalHeading } from '../../components/ui/ModalShell'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { AchievementBadge } from './AchievementBadge'
import { BadgeSlice } from './BadgeSlice'
import { LibraryBadgesNote } from './BadgesPanel'
import { badgeRing, badgeAmount, badgeDay, onOneDay, toNextTier } from './badges'

/** One badge: every tier with its number and its day, and the way to the next. */
export default function BadgeWindow({
  achievement: a,
  opened,
  onClose,
  onExited,
}: {
  achievement: Achievement
  opened: boolean
  onClose: () => void
  onExited: () => void
}) {
  const earned = a.tier > 0
  const reached = a.reachedAt ?? []
  // Tiers that all came on the same day were counted in one go. The month is what is left to say.
  const monthOnly = onOneDay(reached)
  const dayOf = (at: string) => badgeDay(at, monthOnly)
  const next = toNextTier(a)
  const has = badgeAmount(a, a.value)

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      onExitTransitionEnd={onExited}
      title={<ModalHeading title={a.name} description={a.description} />}
      size={MODAL_SIZE.narrow}
    >
      <div className="badge-window">
        <BadgeSlice icon={a.icon} tier={a.tier} earned={earned} ring={badgeRing(a)} size={148} />
        {a.graded ? (
          <div className="badge-window-way">
            <span className="badge-sub">
              {next ? (
                <>
                  <b>{has}</b>, {next}
                </>
              ) : (
                <b>{has}</b>
              )}
            </span>
            {next && (
              <ProgressBar
                kind={a.track === 'Library' ? 'disk' : 'read'}
                value={a.value}
                max={a.nextThreshold ?? 1}
              />
            )}
          </div>
        ) : (
          <span className="badge-sub">
            {earned ? a.unlockedAt ? <EarnedOn day={dayOf(a.unlockedAt)} /> : <Trans>Earned</Trans> : <Trans>Not yet</Trans>}
          </span>
        )}
        {a.graded && (
          <ol className="badge-tiers">
            {a.tiers.map((threshold, i) => {
              const at = reached[i]
              const held = i < a.tier
              return (
                <li key={threshold} data-held={held || undefined}>
                  <AchievementBadge icon={a.icon} tier={i + 1} earned={held} size="md" />
                  <span className="badge-tier-name">{a.tierNames?.[i]}</span>
                  <span className="badge-tier-need tnum">{badgeAmount(a, threshold)}</span>
                  <span className="badge-tier-day tnum">{at ? dayOf(at) : held ? <Trans>Earned</Trans> : <Trans>Not yet</Trans>}</span>
                </li>
              )
            })}
          </ol>
        )}
        {a.track === 'Library' && (
          <p className="badge-note">
            <LibraryBadgesNote />
          </p>
        )}
      </div>
    </Modal>
  )
}

const EarnedOn = ({ day }: { day: string }) => <Trans>Earned {day}</Trans>
