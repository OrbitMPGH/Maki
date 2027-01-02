import type { CSSProperties, HTMLAttributes } from 'react'
import { smallCoverUrl } from '../../lib/coverSrcSet'
import { coverBlur, thumbHashStyle } from '../../lib/thumbhash'
import { useImageReveal } from '../../lib/useImageReveal'

export type ThumbSize = 'sm' | 'md' | 'lg'

type ThumbProps = HTMLAttributes<HTMLSpanElement> & {
  src?: string | null
  alt?: string
  size?: ThumbSize
  /** Overrides the size's width, in px; the 2:3 ratio and the size's radius stay. */
  width?: number
  /** Drawn blurred behind a catalogue cover until it loads. An own cover's address carries its own. */
  thumbHash?: string | null
}

/**
 * A small cover for rows, lists and tables: 2:3, one radius per size, the cover rim, and the brand
 * tile when there is no cover. Poster-sized covers use `CoverCard`.
 */
export function Thumb({ src, alt = '', size = 'md', width, thumbHash, className, style, children, ...rest }: ThumbProps) {
  const resolved = smallCoverUrl(src)
  const reveal = useImageReveal(resolved)
  const hashStyle = resolved ? thumbHashStyle(thumbHash ?? coverBlur(src)) : undefined
  const sized =
    width != null || hashStyle
      ? ({ ...hashStyle, ...(width != null ? { '--thumb-w': `${width}px` } : null), ...style } as CSSProperties)
      : style
  return (
    <span
      {...rest}
      className={className ? `thumb ${className}` : 'thumb'}
      data-size={size}
      data-empty={resolved ? undefined : ''}
      style={sized}
    >
      {resolved && (
        <img
          {...reveal}
          src={resolved}
          alt={alt}
          loading="lazy"
          decoding="async"
        />
      )}
      {children}
    </span>
  )
}
