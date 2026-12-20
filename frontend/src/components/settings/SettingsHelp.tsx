import type { ReactNode } from 'react'
import { Text } from '@mantine/core'
import type { MantineSpacing } from '@mantine/core'

export function SettingsHelp({ children, mb, id }: { children: ReactNode; mb?: MantineSpacing; id?: string }) {
  return (<Text id={id} size="sm" c="var(--ink-3)" mb={mb}> {children} </Text>)
}
