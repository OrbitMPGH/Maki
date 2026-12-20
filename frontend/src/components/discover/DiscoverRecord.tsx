import type { ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { Anchor, Text } from '@mantine/core'

export function DetailRecord({ label, children }: { label: string; children: ReactNode }) {
  return <div className="detail-record"> <Text component="dt" size="xs" c="var(--ink-3)"> {label} </Text> <Text component="dd" size="sm" c="var(--ink)"> {children} </Text> </div>
}

export function Creators({ values, role, onNavigate }:  { values: string[]; role: 'author' | 'artist' | 'studio'; onNavigate: () => void }) {
  return (
    <>
      {values.map((value, i) => (
        <span key={value}>
          {i > 0 && ', '}
          <Anchor component={Link} to={`/creator/${encodeURIComponent(value)}?role=${role}`} onClick={onNavigate} inherit underline="hover">{value}</Anchor>
        </span>
      ))}
    </>
  )
}
