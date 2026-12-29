import type { ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { plural } from '@lingui/core/macro'
import { Plural, Trans } from '@lingui/react/macro'
import { Anchor, Stack, Text } from '@mantine/core'
import { formatReadingTime } from '../../format'

type ReadTimeEstimate = {
  seconds: number
  remainingChapters: number
  style: 'scrolling' | 'paged'
  sampleChapters: number
  seriesSpecific: boolean
}

/**
 * The reading-time estimate's two variable clauses (pace, and whether the sample is series-specific)
 * spelled out per combination, so each stays one full sentence rather than a translated fragment
 * stitched onto untranslated ones.
 */
export function ReadTimeEstimateText({ estimate }: { estimate: ReadTimeEstimate }) {
  const { seconds, style, remainingChapters, sampleChapters, seriesSpecific } = estimate
  const readingTime = formatReadingTime(seconds)
  const chaptersLeft = plural(remainingChapters, { one: '# chapter left', other: '# chapters left' })
  const basis = seriesSpecific
    ? plural(sampleChapters, {
        one: 'based on # chapter from this series',
        other: 'based on # chapters from this series',
      })
    : plural(sampleChapters, { one: 'based on # similar read', other: 'based on # similar reads' })
  return (
      <Stack gap={1}>
        <Text size="sm" fw={600}>
          <Trans>About {readingTime}</Trans>
        </Text>
        <Text size="xs" c="var(--ink-3)">
          {style === 'scrolling' ? (
              <Trans>{chaptersLeft} at your scrolling pace, {basis}.</Trans>
          ) : (
              <Trans>{chaptersLeft} at your paged pace, {basis}.</Trans>
          )}
        </Text>
      </Stack>
  )
}

// The comma in "BookLive Co., Ltd." is part of the name.
const NAME_COMMA = /,(?!\s*(?:Ltd|Inc|LLC|Co|Corp|GmbH)\b\.?\s*(?:,|$))/i

export function CreatorNames({
                        role,
                        names,
                      }: {
  role: 'author' | 'artist' | 'studio'
  names: string
}) {
  const values = names.split(NAME_COMMA).map((n) => n.trim()).filter(Boolean)
  return (
      <Text size="sm" c="var(--ink-2)">
        {values.map((value, i) => (
            <span key={`${i}:${value}`}>
          {i > 0 && ', '}
              <Anchor component={Link} to={`/creator/${encodeURIComponent(value)}?role=${role}`} inherit underline="hover">
            {value}
          </Anchor>
        </span>
        ))}
      </Text>
  )
}

/** Every chapter row, split into whole-numbered chapters and extras when there are extras. */
export function ListedChapters({ known, specials }: { known: number; specials: number }) {
  const main = Math.max(0, known - specials)
  if (specials === 0) return <Plural value={known} one="# chapter" other="# chapters" />
  return (
      <Trans>
        <Plural value={main} one="# chapter" other="# chapters" />,{' '}
        <Plural value={specials} one="# extra" other="# extras" />
      </Trans>
  )
}

/** One labelled line in the Metadata panel. Separated by a hairline, not boxed. */
export function RecordRow({ label, wide, children }: { label: string; wide?: boolean; children: ReactNode }) {
  return (
      <div className="series-record" data-wide={wide || undefined}>
        <Text size="xs" c="var(--ink-3)">
          {label}
        </Text>
        <Text size="sm" c="var(--ink-2)" component="div">
          {children}
        </Text>
      </div>
  )
}
