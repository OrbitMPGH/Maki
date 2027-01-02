import { Text } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Thumb } from '../../components/ui/Thumb'

/** A series by name, linked to the library. A list of series uses `SeriesLine` instead. */
export function SeriesLink({ id, title }: { id: number | null; title: string }) {
  if (id === null) {
    return <Text span>{title}</Text>
  }
  return (
    <Text span component={Link} to={`/series/${id}`} className="stats-series-link">
      {title}
    </Text>
  )
}

/** The cover beside a `SeriesLink`. `large` is 36px wide, otherwise it is the small `Thumb`. */
export function SeriesThumb({
  url,
  alt,
  large,
  seriesId,
}: {
  url: string | null
  alt: string
  large?: boolean
  seriesId?: number | null
}) {
  return (
    <Thumb
      src={url}
      alt={alt}
      size={large ? 'md' : 'sm'}
      width={large ? 36 : undefined}
      aria-hidden={url ? undefined : true}
      data-series-cover={seriesId ?? undefined}
    />
  )
}
