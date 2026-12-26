import { useState } from 'react'
import { Button, Checkbox, Modal, SegmentedControl, Switch, Text } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { SettingRow } from './SettingRow'
import { SettingsRows } from './SettingsRow'
import { useInstantSave } from './useInstantSave'
import { IconBell, IconBellRinging, IconBooks, IconDeviceMobile, IconListCheck } from '../../lib/icons'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { newControlMark, useNewSettingSet } from '../../pages/settings/newSettings'
import { NewSettingPill } from './NewSettingPill'
import { ModalFooter, ModalHeading } from '../ui/ModalShell'
import { MODAL_SIZE } from '../ui/modalSizes'
import {
  INBOX_ADMIN_ONLY,
  visibleInboxCategories,
  INBOX_TYPE_DESCRIPTIONS,
  INBOX_TYPE_LABELS,
  useInboxPrefs,
  useSaveInboxPrefs,
  type InboxEventType,
  type InboxPrefs,
} from '../../api/inbox'
import { usePushPrefs, useSavePushPrefs } from '../../api/push'
import { useSeriesDefaultOptions } from '../ui/seriesNotifications'
import { useAuth } from '../../auth/AuthProvider'
import { useLabel } from '../../i18n-context'
import { formatList } from '../../format'
import { twoColumns } from '../../lib/columns'
import { Plural, Trans, useLingui } from '@lingui/react/macro'

/**
 * Per-event choices for the in-app notification inbox and for push. The card says what is on; the
 * table, a bell column and a push column for each event, opens in a modal in two columns. Turning on
 * push for this device is the Push card's job.
 * <p>
 * Not to be confused with the Discord & webhooks card on the Integrations tab, which manages the
 * instance-wide Discord and webhook connections. Those are admin-only and unaffected by anything
 * here. The two systems are deliberately separate so a chat channel isn't flooded with one
 * person's achievements.
 */
/** Event rows with a Settings registry entry of their own, for the New tab and deep links. */
const TYPE_ENTRIES: Partial<Record<InboxEventType, string>> = {
  newRelatedWork: 'related-work-notifications',
  upscalingGpuFound: 'upscaling-gpu-notifications',
  discoverWeekly: 'discover-weekly-notifications',
}

export function NotificationPrefsSection() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { can, singleUser } = useAuth()
  const isAdmin = can('Admin')

  const { data: prefs } = useInboxPrefs()
  const save = useSaveInboxPrefs()
  const { data: pushPrefs } = usePushPrefs()
  const savePush = useSavePushPrefs()
  const newIds = useNewSettingSet()
  const [open, setOpen] = useState(false)
  const phone = useMediaQuery('(max-width: 48em)') ?? false

  if (!prefs) {
    return null
  }

  const categories = visibleInboxCategories(isAdmin, singleUser).map((category) => ({
    ...category,
    // Belt and braces: the category flag already hides the System block from a reader,
    // but a type could be marked admin-only inside a mixed category later.
    types: category.types.filter((type) => isAdmin || !INBOX_ADMIN_ONLY.includes(type)),
  }))
  const visible = categories.flatMap((c) => c.types)
  const bellOnFor = (type: InboxEventType) => prefs.types[type] ?? true

  function setType(type: InboxEventType, enabled: boolean) {
    save.mutate({ types: { [type]: enabled } })
  }

  const pushed = savePush.isPending && savePush.variables ? savePush.variables : (pushPrefs?.types ?? [])
  function setPush(type: InboxEventType, on: boolean) {
    savePush.mutate(on ? [...pushed.filter((s) => s !== type), type] : pushed.filter((s) => s !== type))
  }

  const bellCount = visible.filter(bellOnFor).length
  const pushedTypes = pushPrefs ? visible.filter((type) => bellOnFor(type) && pushed.includes(type)) : []
  const total = visible.length

  // Two columns of whole categories, so the taller one is as short as it can be.
  const columns = twoColumns(categories, (c) => c.types.length + 1)

  const matrix = (cats: typeof categories) => (
    <div style={{ overflowX: 'auto' }}>
      <table className="notify-matrix">
      <thead>
        <tr>
          <th scope="col">
            <Trans>Event</Trans>
          </th>
          <th scope="col" className="notify-matrix-check">
            <span className="notify-matrix-head">
              <IconBell size={16} aria-hidden />
              <Trans>Bell</Trans>
            </span>
          </th>
          <th scope="col" className="notify-matrix-check">
            <span className="notify-matrix-head">
              <IconDeviceMobile size={16} aria-hidden />
              <Trans>Push</Trans>
            </span>
          </th>
        </tr>
      </thead>
      {cats.map((category) => (
        <tbody key={category.id}>
          <tr className="notify-matrix-category">
            <th scope="rowgroup" colSpan={3}>
              {renderLabel(category.label)}
            </th>
          </tr>
          {category.types.map((type) => {
            const label = renderLabel(INBOX_TYPE_LABELS[type])
            const description = INBOX_TYPE_DESCRIPTIONS[type]
            const bellOn = bellOnFor(type)
            const entryId = TYPE_ENTRIES[type]
            return (
              <tr key={type}>
                <th scope="row">
                  <Text size="sm">
                    {label}
                    {entryId && <NewSettingPill id={entryId} />}
                  </Text>
                  {description && (
                    <Text size="xs" c="var(--ink-3)">
                      {renderLabel(description)}
                    </Text>
                  )}
                </th>
                <td className="notify-matrix-check">
                  <label className="notify-matrix-hit">
                    <Checkbox
                      aria-label={t`${label} in the bell`}
                      checked={bellOn}
                      onChange={(e) => setType(type, e.currentTarget.checked)}
                    />
                  </label>
                </td>
                <td className="notify-matrix-check">
                  <label className="notify-matrix-hit" data-disabled={!pushPrefs || !bellOn || undefined}>
                    <Checkbox
                      aria-label={t`${label} as a push notification`}
                      checked={bellOn && pushed.includes(type)}
                      disabled={!pushPrefs || !bellOn}
                      onChange={(e) => setPush(type, e.currentTarget.checked)}
                    />
                  </label>
                </td>
              </tr>
            )
          })}
        </tbody>
      ))}
      </table>
    </div>
  )

  return (
    <SettingsSection id="notification-prefs" title={<Trans>Notifications</Trans>} panelProps={{ p: 0 }}>
      <SettingsRows>
        <NotificationChoices prefs={prefs} />
        <div className="settings-rows-group" {...newControlMark(newIds, ...Object.values(TYPE_ENTRIES))}>
          <SettingRow
            icon={IconListCheck}
            settingId="related-work-notifications"
            label={t`Events`}
            onOpen={() => setOpen(true)}
            value={
              <span className="notify-summary">
                <span>
                  <IconBell size={16} aria-hidden className="notify-summary-icon" />
                  <Trans>Bell</Trans>{' '}
                  <Plural value={total} one={`${bellCount} of # event`} other={`${bellCount} of # events`} />
                </span>
                <span>
                  <IconDeviceMobile size={16} aria-hidden className="notify-summary-icon" />
                  <Trans>Push</Trans>{' '}
                  {pushedTypes.length === 0 ? (
                    <Trans>Off</Trans>
                  ) : pushedTypes.length <= 3 ? (
                    formatList(pushedTypes.map((type) => renderLabel(INBOX_TYPE_LABELS[type])))
                  ) : (
                    <Plural value={pushedTypes.length} one="# event" other="# events" />
                  )}
                </span>
              </span>
            }
          />
        </div>
      </SettingsRows>

      <Modal opened={open} onClose={() => setOpen(false)} size={MODAL_SIZE.xwide} fullScreen={phone} title={<ModalHeading title={t`Notification events`} />}>
        <div className="notify-columns">
          {columns.map((cats) => (
            <div key={cats[0].id}>{matrix(cats)}</div>
          ))}
        </div>
        <ModalFooter status={<Trans>Push needs Bell on, and push turned on for this device.</Trans>}>
          <Button onClick={() => setOpen(false)}>
            <Trans>Done</Trans>
          </Button>
        </ModalFooter>
      </Modal>
    </SettingsSection>
  )
}

/** The two choices that save at once. Their own mutation, so a failure is said in the row and not in a toast too. */
function NotificationChoices({ prefs }: { prefs: InboxPrefs }) {
  const { t } = useLingui()
  const { mutateAsync } = useSaveInboxPrefs({ silent: true })
  const seriesDefaultOptions = useSeriesDefaultOptions()
  const popup = useInstantSave({ value: prefs.toasts, save: (toasts) => mutateAsync({ toasts }) })
  const series = useInstantSave({
    value: prefs.seriesDefault,
    save: (seriesDefault) => mutateAsync({ seriesDefault }),
  })
  return (
    <>
      <SettingRow
        icon={IconBellRinging}
        label={t`Show a popup when a notification arrives`}
        cue={popup.cue}
        control={<Switch checked={popup.value} onChange={(e) => popup.change(e.currentTarget.checked)} />}
      />
      <SettingRow
        icon={IconBooks}
        label={t`Which series notify me`}
        hint={t`Any series can be set differently from its own page.`}
        cue={series.cue}
        control={
          <SegmentedControl
            value={seriesDefaultOptions.some((o) => o.value === series.value) ? series.value : 'All'}
            onChange={series.change}
            data={seriesDefaultOptions}
          />
        }
      />
    </>
  )
}
