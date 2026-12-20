import type { ReactNode } from 'react'
import { Input } from '@mantine/core'

export function FieldAction({ children }: { children: ReactNode }) {
  return (<Input.Wrapper label={' '} labelProps={{ 'aria-hidden': true }}> <div className="settings-field-action">{children}</div> </Input.Wrapper>)
}
