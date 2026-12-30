import type { Achievement } from '../../api/hooks'
import { Tooltip } from '../../components/ui/Tooltip'
import { BadgeSlice } from './BadgeSlice'
import { badgeRing, badgeDay, newestFirst } from './badges'

/** The badges somebody has, newest first. Pressing one opens it. */
export function AchievementGrid({
  achievements,
  monthOnly,
  onOpen,
}: {
  achievements: Achievement[]
  /** The days are not each badge's own, so they stay out and only the hover says the month. */
  monthOnly: boolean
  onOpen: (key: string) => void
}) {
  return (
    <ul className="badge-grid">
      {newestFirst(achievements).map((a) => {
        const day = a.unlockedAt && badgeDay(a.unlockedAt, monthOnly)
        const badge = (
          <button type="button" className="badge-card" onClick={() => onOpen(a.key)}>
            <BadgeSlice icon={a.icon} tier={a.tier} earned ring={badgeRing(a)} size={96} />
            <span className="badge-name">{a.name}</span>
            <span className="badge-sub">{a.tierName ?? a.description}</span>
            {day && !monthOnly && <span className="badge-day">{day}</span>}
          </button>
        )
        return <li key={a.key}>{day && monthOnly ? <Tooltip label={day}>{badge}</Tooltip> : badge}</li>
      })}
    </ul>
  )
}
