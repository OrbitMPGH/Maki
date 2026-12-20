import type { CSSProperties, HTMLAttributes } from 'react'
import { smallCoverUrl } from '../../lib/coverSrcSet'
import { thumbHashStyle } from '../../lib/thumbhash'
import { useImageReveal } from '../../lib/useImageReveal'

export type ThumbSize = 'sm' | 'md' | 'lg'
type ThumbProps = HTMLAttributes<HTMLSpanElement> &  {
  src?: string | null; alt?: string; size?: ThumbSize; width?: number; thumbHash?: string | null;
}

export function Thumb({ src, alt = '', size = 'md', width, thumbHash, className, style, children, ...rest }: ThumbProps) {
  const resolved = smallCoverUrl(src)
  const reveal = useImageReveal(resolved)
  const hashStyle = resolved ? thumbHashStyle(thumbHash) : undefined
  const sized = width != null || hashStyle ? ({ ...hashStyle, ...(width != null ? { '--thumb-w': `${width}px` } : null), ...style } as CSSProperties) : style
  return (
    <span {...rest} className={className ? `thumb ${className}` : 'thumb'} data-size={size} data-empty={resolved ? undefined : ''} style={sized}>
      {resolved && (<img {...reveal} src={resolved} alt={alt} loading="lazy" decoding="async" />)}
      {children}
    </span>
  )
}
