import { memo, useEffect, useRef, type Ref } from 'react'
import { useLingui } from '@lingui/react/macro'

const PageStripItem = memo(function PageStripItem({ src, index, pageNumber, isCurrent, bookmarked, noted, currentRef, onSelect }:  {
  src: string; index: number; pageNumber: number; isCurrent: boolean; bookmarked: boolean; noted: boolean;
  currentRef?: Ref<HTMLButtonElement>; onSelect: (page: number) => void;
}) {
  const { t } = useLingui()
  return (
    <button
      type="button" ref={currentRef} className="reader-strip-item" data-current={isCurrent} data-bookmarked={bookmarked} data-noted={noted} onClick={() => onSelect(index)}
      aria-label={
        bookmarked && noted
          ? t`Go to page ${pageNumber} (bookmarked, has notes)`
          : bookmarked ? t`Go to page ${pageNumber} (bookmarked)` : noted ? t`Go to page ${pageNumber} (has notes)` : t`Go to page ${pageNumber}`
      }
      aria-current={isCurrent}
    >
      <img src={src} alt="" loading="lazy" decoding="async" draggable={false} />
      <span>{pageNumber}</span>
    </button>
  )
})

export default function PageStrip({ urls, first = 0, last = urls.length - 1, page, bookmarks, notedPages, onSelect, rtl }:  {
  urls: string[]; first?: number; last?: number; page: number; bookmarks: Set<number>; notedPages: ReadonlySet<number>;
  onSelect: (page: number) => void; rtl: boolean;
}) {
  const current = useRef<HTMLButtonElement>(null)
  useEffect(() => { current.current?.scrollIntoView({ block: 'nearest', inline: 'center' }) }, [page])
  return (
    <div className="reader-strip" style={{ flexDirection: rtl ? 'row-reverse' : 'row' }}>
      {urls.slice(first, last + 1).map((src, at) => {
        const index = first + at
        const isCurrent = index === page
        return (
          <PageStripItem
            key={src} src={src} index={index} pageNumber={at + 1} isCurrent={isCurrent} bookmarked={bookmarks.has(index)}
            noted={notedPages.has(index)} currentRef={isCurrent ? current : undefined} onSelect={onSelect}
          />
        )
      })}
    </div>
  )
}
