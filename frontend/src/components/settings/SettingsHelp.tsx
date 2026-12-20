import { Muted } from '@/components/ui/Text'
import type { ReactNode } from 'react'
import type { MantineSpacing } from '@mantine/core'

export function SettingsHelp({ children, mb, id }: { children: ReactNode; mb?: MantineSpacing; id?: string }) {
  return (<Muted id={id} mb={mb}> {children} </Muted>)
}
