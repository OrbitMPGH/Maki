import type { ImgHTMLAttributes } from 'react'
import { thumbHashStyle } from '../../lib/thumbhash'
import { fadeInImage } from '../../lib/useImageReveal'

type FadeCoverProps = Omit<ImgHTMLAttributes<HTMLImageElement>, 'className' | 'style'> &  { thumbHash?: string | null; className?: string }

export function FadeCover({ thumbHash, className, alt = '', ...img }: FadeCoverProps) {
  return <span className={className ? `fade-cover ${className}` : 'fade-cover'} style={thumbHashStyle(thumbHash)}><img {...img} {...fadeInImage} alt={alt} /></span>
}
