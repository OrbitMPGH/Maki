import { Text } from '@mantine/core'
import { Link } from 'react-router-dom'
import { useLingui } from '@lingui/react/macro'
import { Thumb } from '../../components/ui/Thumb'

export function SeriesLink({ id, title, onOpen }: { id: number | null; title: string; onOpen?: () => void }) {
  const { t } = useLingui()
  if (onOpen) {
    return (
      <Text span component="button" type="button" className="stats-series-link" onClick={onOpen} aria-label={t`Open ${title} in Discover`}>
        {title}
      </Text>
    )
  }
  if (id === null) return <Text span>{title}</Text>
  return <Text span component={Link} to={`/series/${id}`} className="stats-series-link">{title}</Text>
}

export function SeriesThumb({ url, alt, large, seriesId }: { url: string | null; alt: string; large?: boolean; seriesId?: number | null }) {
  return (
    <Thumb
      className="stats-thumb"
      src={url}
      alt={alt}
      size={large ? 'md' : 'sm'}
      aria-hidden={url ? undefined : true}
      data-series-cover={seriesId ?? undefined}
    />
  )
}
