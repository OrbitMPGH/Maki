import { Muted } from '@/components/ui/Text'
import type { ReactNode } from 'react'
import { Group, Stack, Title } from '@mantine/core'

export function PageHeader({ title, description, actions, compact, className }:  { title: ReactNode; description?: ReactNode; actions?: ReactNode; compact?: boolean; className?: string }) {
  const heading = (
    <Stack gap={2} style={{ minWidth: 0 }} className="page-header-title">
      <Title order={1}>{title}</Title>
      {description && (<Muted maw={620}> {description} </Muted>)}
    </Stack>
  )
  return (
    <Group
      className={className ? `page-header ${className}` : 'page-header'} data-compact={compact || undefined} justify="space-between" align="flex-start" wrap="wrap" gap="sm" mb="lg"
    >
      {heading}
      {actions && (<Group gap="xs" className="page-header-actions"> {actions} </Group>)}
    </Group>
  )
}
