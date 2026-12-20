import type { ReactNode } from 'react'
import { Group, Stack, Text, Title } from '@mantine/core'

export function PageHeader({ title, description, actions, compact, className }:  { title: ReactNode; description?: ReactNode; actions?: ReactNode; compact?: boolean; className?: string }) {
  const heading = (
    <Stack gap={2} style={{ minWidth: 0 }} className="page-header-title">
      <Title order={1}>{title}</Title>
      {description && (<Text size="sm" c="var(--ink-3)" maw={620}> {description} </Text>)}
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
