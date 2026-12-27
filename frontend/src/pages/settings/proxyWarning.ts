import { t as now } from '@lingui/core/macro'
import { notifications } from '../../lib/toast'

/** What a proxy that works still has to be told about: it lets others in on private addresses, or may. Answers whether it said so. */
export function sayProxyWarning(result: { allowsPrivate: boolean | null }, name: string): boolean {
  if (result.allowsPrivate === false) return false
  notifications.show(
    result.allowsPrivate
      ? {
          message: now`The proxy reached ${name}, but it also connects to private addresses. Set it to refuse them.`,
          color: 'var(--warn)',
        }
      : {
          message: now`The proxy reached ${name}. Maki could not tell whether it refuses private addresses.`,
          color: 'var(--ok)',
        },
  )
  return true
}
