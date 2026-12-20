import { Group } from '@mantine/core'
import type { MouseEvent, ReactNode } from 'react'
import { useLingui } from '@lingui/react/macro'
import type { MetadataLink } from '../api/types'
import { siteInfo } from '../lib/metadataSites'
import { MetadataSiteIcon } from './MetadataSiteIcon'
import { Tooltip } from './ui/Tooltip'

export function MetadataLinks({ links, scoredExtra, extra }:  { links: MetadataLink[]; chips?: boolean; scoredExtra?: ReactNode; extra?: ReactNode }) {
  const { t } = useLingui()
  if (links.length === 0 && !scoredExtra && !extra) return null
  const open = (e: MouseEvent, url: string) => { e.preventDefault(); e.stopPropagation(); window.open(url, '_blank', 'noopener,noreferrer') }
  const chip = (link: MetadataLink) => {
    const info = siteInfo(link.site)
    const { label } = info
    const score = link.score != null ? String(link.score) : null
    const tip = link.votes != null ? t`${label}, ${link.votes.toLocaleString()} votes` : label
    return (
      <Tooltip key={link.site} label={tip} openDelay={300}>
        <button
          type="button" className="tag-chip site-chip" data-bare={score ? undefined : true} role="link"
          aria-label={score ? t`Open on ${label}, rated ${score}` : t`Open on ${label}`} onClick={(e) => open(e, link.url)}
        >
          <MetadataSiteIcon site={link.site} monogram={info.short} size={15} />
          {score && <span className="tnum">{score}</span>}
        </button>
      </Tooltip>
    )
  }
  return (
    <Group gap={6} wrap="wrap" align="center">{links.filter((link) => link.score != null).map(chip)} {scoredExtra} {links.filter((link) => link.score == null).map(chip)} {extra}</Group>
  )
}
