import { i18n } from '@lingui/core'

export function formatList(parts: string[]): string { return typeof Intl.ListFormat === 'function' ? new Intl.ListFormat(i18n.locale || undefined).format(parts) : parts.join(', ') }
