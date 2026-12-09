import type { ImgHTMLAttributes } from 'react'
import { thumbHashStyle } from '../../lib/thumbhash'
import { fadeInImage } from '../../lib/useImageReveal'

type FadeCoverProps = Omit<ImgHTMLAttributes<HTMLImageElement>, 'className' | 'style'> & {
  thumbHash?: string | null
  /** Sizes and shapes the frame; the image fills it. */
  className?: string
}

/**
 * A cover whose ThumbHash sits on a frame behind it, so the loaded image fades in over the blur
 * instead of replacing it in one frame. For covers sized by their own class with no frame around them.
 */
export function FadeCover({ thumbHash, className, alt = '', ...img }: FadeCoverProps) {
  return (
    <span className={className ? `fade-cover ${className}` : 'fade-cover'} style={thumbHashStyle(thumbHash)}>
      <img {...img} {...fadeInImage} alt={alt} />
    </span>
  )
}
