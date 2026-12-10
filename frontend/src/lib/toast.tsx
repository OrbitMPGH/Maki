import { Button, Group, Notification, Portal, Text } from '@mantine/core'
import { t } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import type { CSSProperties, ReactNode } from 'react'
import { Toaster, toast } from 'sonner'
import { IconAlertCircle, IconAlertTriangle, IconCircleCheck, IconInfoCircle, type Icon } from './icons'
import { toastDuration } from './a11yPrefs'

export interface ToastData {
  /** Showing a toast with an id that is already up replaces it in place. */
  id?: string
  title?: ReactNode
  message: ReactNode
  /** A tone token such as `var(--ok)`; none takes the accent. */
  color?: string
  icon?: ReactNode
  loading?: boolean
  /** Milliseconds on screen, or false to stay until dismissed. Settings > Accessibility can lengthen it. */
  autoClose?: number | false
  /**
   * The toast holds a control someone may need, such as Undo. It stays at least `ACTION_DURATION`,
   * since a keyboard or screen reader user first has to hear it and then reach it (Alt+T).
   */
  withAction?: boolean
  withCloseButton?: boolean
  /** Runs however the toast goes: its close button, a swipe, or `hide`. Not on timing out. */
  onClose?: () => void
  /** Runs when the toast times out. */
  onTimeout?: () => void
}

export interface UndoToastData {
  message: ReactNode
  onUndo: () => void
  /** Runs once when the toast goes any other way: closed, swiped or timed out. */
  onKeep?: () => void
  autoClose?: number
}

const TOAST_DURATION = 6000
const ACTION_DURATION = 30_000

// Sonner numbers toasts with no id itself, and `hide` takes the string `show` returned, which would
// never match a numeric id. Every toast gets a string one here instead.
let nextId = 0

const ERROR_TONES = new Set(['var(--danger)'])

const TONE_ICONS: Record<string, Icon> = {
  'var(--ok)': IconCircleCheck,
  'var(--danger)': IconAlertCircle,
  'var(--warn)': IconAlertTriangle,
}

/**
 * Sonner owns the behaviour (stacking, swipe to dismiss, pausing on hover and in a hidden tab) and
 * Mantine's Notification draws each toast, so a toast keeps Maki's look and theme.css styles it as
 * before. Every toast carries an icon in its tone: without one Mantine draws a coloured bar down
 * the left edge.
 *
 * Sonner's list is already a polite live region, so only an error keeps Mantine's `role="alert"`;
 * the rest would otherwise interrupt a screen reader the way an error does.
 */
function show(data: ToastData): string {
  const Tone = TONE_ICONS[data.color ?? ''] ?? IconInfoCircle
  const icon = data.loading ? undefined : (data.icon ?? <Tone size={18} />)
  const id = data.id ?? `toast-${++nextId}`
  // A loading toast stays until the call that started it replaces or hides it.
  const asked = data.autoClose ?? (data.loading ? false : TOAST_DURATION)
  // The Notification timing choice applies here, once, so no call site has to know about it. It
  // scales the action floor too, so Longer gives an Undo more time than Standard.
  const duration = asked === false ? Infinity : toastDuration(asked, data.withAction ? ACTION_DURATION : 0)
  toast.custom(
      (toastId) => (
          <Notification
              className="maki-toast"
              role={ERROR_TONES.has(data.color ?? '') ? 'alert' : 'presentation'}
              title={data.title}
              color={data.color}
              icon={icon}
              loading={data.loading}
              withCloseButton={data.withCloseButton ?? true}
              onClose={() => toast.dismiss(toastId)}
          >
            {data.message}
          </Notification>
      ),
      {
        id,
        duration,
        onDismiss: data.onClose,
        onAutoClose: data.onTimeout,
      },
  )
  return id
}

/** A toast with an Undo button. Exactly one of `onUndo` and `onKeep` runs. */
function showUndo({ message, onUndo, onKeep, autoClose }: UndoToastData): string {
  let settled = false
  const settle = (undo: boolean) => {
    if (settled) return
    settled = true
    if (undo) onUndo()
    else onKeep?.()
  }
  const id = show({
    autoClose,
    withAction: true,
    onClose: () => settle(false),
    onTimeout: () => settle(false),
    message: (
        <Group gap="xs" wrap="wrap">
          <Text size="sm">{message}</Text>
          <Button
              size="xs"
              variant="subtle"
              onClick={() => {
                settle(true)
                toast.dismiss(id)
              }}
          >
            {t`Undo`}
          </Button>
        </Group>
    ),
  })
  return id
}

/** Import this, never `sonner` directly, so every toast goes through the same look. */
export const notifications = {
  show,
  /** Replaces the toast with `data.id`, or shows a new one when it has already gone. */
  update: show,
  hide: (id: string) => {
    toast.dismiss(id)
  },
  undo: showUndo,
  /** Dismisses every toast. */
  clean: () => {
    toast.dismiss()
  },
}

/**
 * Mounted once, in the app shell and Storybook's provider tree. Portalled to the body as Mantine's
 * toasts were: Sonner renders in place, and a transformed ancestor (a page transition) would turn
 * its fixed position into one relative to that ancestor.
 */
export function AppToaster() {
  const { t } = useLingui()
  return (
      <Portal>
        <Toaster
            position="bottom-right"
            duration={TOAST_DURATION}
            visibleToasts={4}
            gap={10}
            offset={16}
            mobileOffset={12}
            containerAriaLabel={t`Notifications`}
            className="maki-toaster"
            style={{ '--width': '440px' } as CSSProperties}
        />
      </Portal>
  )
}
