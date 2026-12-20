import { ActionIcon, Button, Text, type ActionIconProps, type ButtonProps, type TextProps } from '@mantine/core'
import type { ComponentProps } from 'react'

type MutedProps = TextProps & Omit<ComponentProps<'p'>, keyof TextProps>
type DefBtnProps = ButtonProps & Omit<ComponentProps<'button'>, keyof ButtonProps>
type SubtleIconProps = ActionIconProps & Omit<ComponentProps<'button'>, keyof ActionIconProps>

export const Muted = (props: MutedProps) => <Text size="sm" c="var(--ink-3)" {...props} />
export const Hint = (props: MutedProps) => <Text size="xs" c="var(--ink-3)" {...props} />
export const DefBtn = (props: DefBtnProps) => <Button variant="default" {...props} />
export const XsBtn = (props: DefBtnProps) => <Button size="xs" variant="default" {...props} />
export const SubtleIcon = (props: SubtleIconProps) => <ActionIcon variant="subtle" color="var(--neutral)" {...props} />
