import { ActionIcon, Button, Text, type ActionIconProps, type ButtonProps, type TextProps } from '@mantine/core'
import { forwardRef, type ComponentProps } from 'react'

type MutedProps = TextProps & Omit<ComponentProps<'p'>, keyof TextProps>
type DefBtnProps = ButtonProps & Omit<ComponentProps<'button'>, keyof ButtonProps>
type SubtleIconProps = ActionIconProps & Omit<ComponentProps<'button'>, keyof ActionIconProps>

export const Muted = forwardRef<HTMLParagraphElement, MutedProps>((props, ref) => <Text ref={ref} size="sm" c="var(--ink-3)" {...props} />)
export const Hint = forwardRef<HTMLParagraphElement, MutedProps>((props, ref) => <Text ref={ref} size="xs" c="var(--ink-3)" {...props} />)
export const DefBtn = forwardRef<HTMLButtonElement, DefBtnProps>((props, ref) => <Button ref={ref} variant="default" {...props} />)
export const XsBtn = forwardRef<HTMLButtonElement, DefBtnProps>((props, ref) => <Button ref={ref} size="xs" variant="default" {...props} />)
export const SubtleIcon = forwardRef<HTMLButtonElement, SubtleIconProps>((props, ref) => <ActionIcon ref={ref} variant="subtle" color="var(--neutral)" {...props} />)
