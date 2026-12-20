import { Button, Group, Notification, Portal, Text } from '@mantine/core'
import { t } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import type { CSSProperties, ReactNode } from 'react'
import { Toaster, toast } from 'sonner'
import { IconAlertCircle, IconAlertTriangle, IconCircleCheck, IconInfoCircle, type Icon } from './icons'
import { toastDuration } from './a11yPrefs'

export interface ToastData {
  id?: string; title?: ReactNode; message: ReactNode; color?: string; icon?: ReactNode; loading?: boolean; autoClose?: number | false;
  withAction?: boolean; withCloseButton?: boolean; onClose?: () => void; onTimeout?: () => void;
}
export interface UndoToastData { message: ReactNode; onUndo: () => void; onKeep?: () => void; autoClose?: number }
const TOAST_DURATION = 6000
const ACTION_DURATION = 30_000
let nextId = 0
const ERROR_TONES = new Set(['var(--danger)'])
const TONE_ICONS: Record<string, Icon> = { 'var(--ok)': IconCircleCheck, 'var(--danger)': IconAlertCircle, 'var(--warn)': IconAlertTriangle }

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
            className="maki-toast" role={ERROR_TONES.has(data.color ?? '') ? 'alert' : 'presentation'} title={data.title} color={data.color}
            icon={icon} loading={data.loading} withCloseButton={data.withCloseButton ?? true} onClose={() => toast.dismiss(toastId)}
          >
            {data.message}
          </Notification>
      ),
      { id, duration, onDismiss: data.onClose, onAutoClose: data.onTimeout },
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
          <Button size="xs" variant="subtle" onClick={() => { settle(true); toast.dismiss(id) }}>
            {t`Undo`}
          </Button>
        </Group>
    ),
  })
  return id
}

/** Import this, never `sonner` directly, so every toast goes through the same look. */
export const notifications = { show, update: show, hide: (id: string) => { toast.dismiss(id) }, undo: showUndo, clean: () => { toast.dismiss() } }
export const okToast = (message: ReactNode, title?: ReactNode) => show({ ...(title ? { title } : {}), message, color: 'var(--ok)' })
export const errToast = (message: ReactNode, title?: ReactNode) => show({ ...(title ? { title } : {}), message, color: 'var(--danger)' })
export const warnToast = (message: ReactNode, title?: ReactNode) => show({ ...(title ? { title } : {}), message, color: 'var(--warn)' })
export const savedToast = () => okToast(t`Saved`)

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
          position="bottom-right" duration={TOAST_DURATION} visibleToasts={4} gap={10} offset={16} mobileOffset={12}
          containerAriaLabel={t`Notifications`} className="maki-toaster" style={{ '--width': '440px' } as CSSProperties}
        />
      </Portal>
  )
}
