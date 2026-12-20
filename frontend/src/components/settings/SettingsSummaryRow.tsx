import { XsBtn } from '@/components/ui/Text'
import type { ComponentType, ReactNode } from 'react'
import { Text } from '@mantine/core'

type IconComponent = ComponentType<{ size?: number; 'aria-hidden'?: boolean }>

export function SettingsSummaryRow({ label, summary, icon: Icon, action, onClick, disabled, ...attrs }:  {
  label: ReactNode; summary: ReactNode; icon: IconComponent; action: ReactNode; onClick: () => void; disabled?: boolean; id?: string;
  'data-new-control'?: string;
}) {
  return (
    <div className="settings-summary-row" {...attrs}>
      <div className="settings-summary"><Text size="sm" fw={500}> {label} </Text><Text component="div" size="sm" c="var(--ink-3)"> {summary} </Text></div>
      <XsBtn leftSection={<Icon size={16} aria-hidden />} disabled={disabled} onClick={onClick} className="settings-summary-action">{action}</XsBtn>
    </div>
  )
}
