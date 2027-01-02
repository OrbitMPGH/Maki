import '../../styles/settings-phone.css'
import { useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { IconChevronRight, type Icon } from '../../lib/icons'
import { Panel } from '../ui/Panel'

export interface PhoneListTab {
  key: string
  label: string
  icon: Icon
  /** What stands on it, in a few names. */
  about?: string
  /** How many settings on it are new. */
  count?: number
}

/** Left in the history entry of a tab that was opened from the list, so its arrow can go back to it. */
export const FROM_LIST = { fromSettingsList: true }
export const cameFromList = (state: unknown) => (state as typeof FROM_LIST | null)?.fromSettingsList === true

/** The tabs of Settings as a list, which is what Settings opens on on a phone. A group without tabs is left out. */
export function SettingsPhoneList({ groups, onOpen }: { groups: PhoneListTab[][]; onOpen: (key: string) => void }) {
  const { t } = useLingui()
  return (
    <nav className="settings-phone-list" aria-label={t`Settings`}>
      {groups
        .filter((tabs) => tabs.length > 0)
        .map((tabs) => (
          <Panel key={tabs[0].key} p={0} className="settings-phone-group">
            {tabs.map(({ key, label, icon: Glyph, about, count }) => (
              <Link
                key={key}
                to={`/settings?tab=${key}`}
                state={FROM_LIST}
                className="settings-phone-row"
                data-tab={key}
                onClick={() => onOpen(key)}
              >
                <Glyph size={20} className="settings-phone-icon" aria-hidden />
                <span className="settings-phone-text">
                  <span className="settings-phone-name">{label}</span>
                  {about && <span className="settings-phone-about">{about}</span>}
                </span>
                {count !== undefined && <span className="settings-phone-count">{count}</span>}
                <IconChevronRight size={16} className="settings-phone-chevron" aria-hidden />
              </Link>
            ))}
          </Panel>
        ))}
    </nav>
  )
}
