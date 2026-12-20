import type { ComponentProps, ReactNode } from 'react'
import { ActionIcon, Group, Input, SegmentedControl, TextInput, type ActionIconProps, type InputWrapperProps, type SegmentedControlProps, type TextInputProps } from '@mantine/core'
import { IconArrowDown, IconArrowUp, IconTrash } from '../../lib/icons'
import { Tooltip } from '../ui/Tooltip'
import type { useReorderFocus } from '../../lib/reorder'
export { FormModal, type FormModalProps } from '../FormModal'
type MoveButton = ReturnType<typeof useReorderFocus>

export function IconAction({ label, icon, tooltip = true, variant = 'subtle', ...props }:  { label: string; icon: ReactNode; tooltip?: boolean } & Omit<ActionIconProps, 'children'> & Pick<ComponentProps<'button'>, 'onClick' | 'disabled' | 'type' | 'draggable'>) {
  const button = (<ActionIcon variant={variant} aria-label={label} {...props}> {icon} </ActionIcon>)
  return tooltip ? <Tooltip label={label}>{button}</Tooltip> : button
}

export function ChoiceField({ label, description, ariaLabel, mb, mt = 4, data, value, onChange, disabled, size, fullWidth }:  {
  label: ReactNode; description?: ReactNode; ariaLabel?: string; mb?: InputWrapperProps['mb']; mt?: SegmentedControlProps['mt'];
  data: SegmentedControlProps['data']; value: string; onChange: (value: string) => void; disabled?: boolean;
  size?: SegmentedControlProps['size']; fullWidth?: boolean;
}) {
  return (
    <Input.Wrapper label={label} description={description} mb={mb}>
      <SegmentedControl
        mt={mt} aria-label={ariaLabel ?? (typeof label === 'string' ? label : undefined)} data={data} value={value} onChange={onChange}
        disabled={disabled} size={size} fullWidth={fullWidth}
      />
    </Input.Wrapper>
  )
}

export function SecretInput({ saved, savedPlaceholder, clearLabel, onClear, placeholder, ...props }:  { saved?: boolean; savedPlaceholder?: string; clearLabel?: string; onClear?: () => void } & Omit<TextInputProps, 'type'>) {
  const showClear = Boolean(saved && onClear && clearLabel)
  return (
    <TextInput
      type="password" autoComplete="new-password" placeholder={saved && savedPlaceholder ? savedPlaceholder : placeholder}
      rightSection={showClear ? <IconAction label={clearLabel!} icon={<IconTrash size={16} />} color="var(--neutral)" size="sm" onClick={onClear} /> : undefined}
      rightSectionPointerEvents={showClear ? 'all' : undefined} {...props}
    />
  )
}

export function ReorderButtons({ moveButton, itemKey, index, total, upLabel, downLabel, onMove, size = 'sm', color = 'var(--neutral)' }:  {
  moveButton: MoveButton; itemKey: string; index: number; total: number; upLabel: string; downLabel: string;
  onMove: (direction: -1 | 1) => void; size?: ActionIconProps['size']; color?: string;
}) {
  return (
    <Group gap={2} wrap="nowrap">
      <ActionIcon variant="subtle" size={size} color={color} aria-label={upLabel} {...moveButton(`${itemKey}:up`, index === 0, () => onMove(-1))}><IconArrowUp size={16} /></ActionIcon>
      <ActionIcon variant="subtle" size={size} color={color} aria-label={downLabel} {...moveButton(`${itemKey}:down`, index === total - 1, () => onMove(1))}>
        <IconArrowDown size={16} />
      </ActionIcon>
    </Group>
  )
}
