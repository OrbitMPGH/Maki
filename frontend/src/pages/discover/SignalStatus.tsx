import type { Icon } from '../../lib/icons'

export interface SignalStatusInfo { icon: Icon; label: string; color: string; iconColor?: string }

export function SignalStatus({ icon: StatusIcon, label, color, iconColor }: SignalStatusInfo) {
  return <span className="signal-status" style={{ color }}><StatusIcon size={16} aria-hidden style={iconColor ? { color: iconColor } : undefined} />{label}</span>
}
