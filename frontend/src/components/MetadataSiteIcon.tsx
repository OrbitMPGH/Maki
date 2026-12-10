import { useState } from 'react'

/** Each site's own favicon, embedded so the marks keep their colours and work offline. MangaBaka's
 * is drawn round, the rest are already shaped in the image. */
const SITE_ICONS: Record<string, string> = {
  mangabaka: '/site-icons/mangabaka.webp',
  anilist: '/site-icons/anilist.webp',
  myanimelist: '/site-icons/myanimelist.webp',
  mangaupdates: '/site-icons/mangaupdates.webp',
  kitsu: '/site-icons/kitsu.webp',
  mangadex: '/site-icons/mangadex.webp',
}

/** Site icon: the site's favicon, or a monogram for a site without one. */
export function MetadataSiteIcon({
  site,
  monogram,
  size = 14,
}: {
  site: string
  monogram: string
  size?: number
}) {
  const icon = SITE_ICONS[site]
  // A favicon that fails to load falls back to the monogram rather than leaving an empty chip.
  // Keyed by URL, so a row reused for another site tries that site's icon.
  const [broken, setBroken] = useState<string | null>(null)
  if (icon && broken !== icon) {
    return (
      <img
        src={icon}
        onError={() => setBroken(icon)}
        alt=""
        width={size}
        height={size}
        loading="lazy"
        decoding="async"
        style={{
          borderRadius: site === 'mangabaka' ? '50%' : undefined,
          display: 'block',
          objectFit: 'cover',
        }}
      />
    )
  }

  return (
    <svg width={size} height={size} viewBox="0 0 24 24" role="img" aria-hidden="true">
      <circle cx="12" cy="12" r="11" fill="currentColor" fillOpacity={0.18} stroke="currentColor" />
      <text
        x="12"
        y="12"
        textAnchor="middle"
        dominantBaseline="central"
        fontSize={monogram.length > 1 ? 9 : 12}
        fontWeight={700}
        fill="currentColor"
      >
        {monogram}
      </text>
    </svg>
  )
}
