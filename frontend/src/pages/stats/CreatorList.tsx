import { Text } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Plural, Select, Trans } from '@lingui/react/macro'
import type { CreatorReturnDto } from '../../api/stats'

function initials(name: string): string {
  const parts = name.trim().split(/\s+/).filter(Boolean)
  if (parts.length === 0) return '?'
  return (parts[0][0] + (parts.length > 1 ? parts[parts.length - 1][0] : '')).toUpperCase()
}

export function CreatorList({ creators, max = 8 }: { creators: CreatorReturnDto[]; max?: number }) {
  return (
    <ul className="stats-rows">
      {creators.slice(0, max).map((creator) => {
        const kind = creator.story && creator.art ? 'both' : creator.story ? 'story' : creator.art ? 'art' : 'none'
        return (
          <li className="stats-row" key={creator.name}>
            <div className="stats-avatar" aria-hidden style={{ width: 36, height: 36, fontWeight: 700, fontSize: 13, color: 'var(--ink-2)' }}>
              {initials(creator.name)}
            </div>
            <div style={{ minWidth: 0 }}>
              <Text component={Link} to={`/creator/${encodeURIComponent(creator.name)}`} className="stats-row-title" style={{ display: 'block' }}>
                {creator.name}
              </Text>
              <span className="stats-row-sub">
                <Trans>
                  <Select value={kind} _both="Story and art" _story="Story" _art="Art" other="" />
                </Trans>
              </span>
            </div>
            <span className="stats-row-value">
              <Plural value={creator.seriesRead} one="# series" other="# series" />
            </span>
          </li>
        )
      })}
    </ul>
  )
}
