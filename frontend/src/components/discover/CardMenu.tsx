import { useQueryClient } from '@tanstack/react-query'
import { useLingui } from '@lingui/react/macro'
import { IconBookmark, IconBookmarkFilled, IconEyeOff, IconThumbDown } from '../../lib/icons'
import { Menu } from '../ui/Menu'
import { cardMenu, type CardMenuTarget } from './cardPress'
import { hideTitle, notForMe } from './feedbackActions'
import { useShortlistToggle } from './shortlistActions'

/** What a card offers on a long press or a right click, at the place that was pressed. */
export default function CardMenu({ target, opened, onExited }: { target: CardMenuTarget; opened: boolean; onExited: () => void }) {
  const { t } = useLingui()
  const client = useQueryClient()
  const { providerId, title: name, cover, savedFrom, x, y } = target
  const { saved, toggle } = useShortlistToggle(providerId, name, savedFrom, cover)
  const entry = { id: Number(providerId), title: name, cover }
  return (
    <Menu
      opened={opened}
      onChange={(open) => {
        if (!open) cardMenu.close()
      }}
      onExitTransitionEnd={onExited}
      position="bottom-start"
      offset={0}
      withinPortal
      returnFocus
      zIndex={2000}
      sheetTitle={name}
    >
      <Menu.Target>
        <span className="card-menu-point" style={{ left: x, top: y }} aria-hidden />
      </Menu.Target>
      <Menu.Dropdown aria-label={t`Options for ${name}`}>
        <Menu.Item leftSection={saved ? <IconBookmarkFilled size={16} /> : <IconBookmark size={16} />} onClick={toggle}>
          {saved ? t`Remove from shortlist` : t`Shortlist`}
        </Menu.Item>
        <Menu.Item leftSection={<IconThumbDown size={16} />} onClick={() => notForMe(client, entry)}>
          {t`Not for me`}
        </Menu.Item>
        <Menu.Item leftSection={<IconEyeOff size={16} />} onClick={() => hideTitle(client, entry)}>
          {t`Hide this title`}
        </Menu.Item>
      </Menu.Dropdown>
    </Menu>
  )
}
