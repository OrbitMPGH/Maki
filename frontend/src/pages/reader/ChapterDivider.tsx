import { Button } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { IconCheck } from '../../lib/icons'

/**
 * The break between two chapters of one continuous strip, below the last page of the one above. It fills
 * the screen from side to side, or it would pass for one more gap between two panels.
 * `pages` is null until the next chapter has its place below; a chapter that cannot be opened says why.
 */
export default function ChapterDivider({
  label: chapterLabel,
  title = null,
  aboveLabel,
  aboveRead = false,
  pages = null,
  failed = null,
  onShowRecap,
}: {
  label: string
  /** The chapter's own title, when it has one the label does not already say. */
  title?: string | null
  aboveLabel: string
  /** Finishing the chapter above is recorded. */
  aboveRead?: boolean
  pages?: number | null
  failed?: { hasFile: boolean; seriesId: number } | null
  /** Set while the recap the chapter opens with is left out: puts it back below the break. */
  onShowRecap?: () => void
}) {
  const { t } = useLingui()
  return (
    <div className="reader-divider reader-ground-text" data-state={failed ? 'failed' : pages === null ? 'loading' : 'next'}>
      <span className="reader-divider-line">
        {aboveRead ? (
          <>
            <IconCheck size={16} aria-hidden />
            <Trans>{aboveLabel} read</Trans>
          </>
        ) : (
          <Trans>End of {aboveLabel}</Trans>
        )}
      </span>
      <h2 className="reader-divider-heading">
        {!failed ? chapterLabel : failed.hasFile ? t`${chapterLabel} can't be opened` : t`${chapterLabel} has no file here`}
      </h2>
      {title && !failed && <span className="reader-divider-title">{title}</span>}
      {failed ? (
        <>
          <span className="reader-divider-line">
            {failed.hasFile ? t`Its file is missing from the disk or damaged.` : t`It is listed, but not on disk.`}
          </span>
          {/* The strip under it takes a click for the bars. */}
          <Button
            component={Link}
            to={`/series/${failed.seriesId}`}
            variant="default"
            size="sm"
            className="reader-dark"
            onClick={(event) => event.stopPropagation()}
          >
            <Trans>Back to series</Trans>
          </Button>
        </>
      ) : pages === null ? (
        <span className="reader-divider-line" role="status">
          <Trans>Loading…</Trans>
        </span>
      ) : (
        <span className="reader-divider-line">
          <Plural value={pages} one="# page" other="# pages" />
        </span>
      )}
      {onShowRecap && (
        <span className="reader-divider-line">
          <Trans>Recap skipped</Trans>
          <Button
            variant="default"
            size="xs"
            className="reader-dark"
            onClick={(event) => {
              event.stopPropagation()
              onShowRecap()
            }}
          >
            <Trans>Show</Trans>
          </Button>
        </span>
      )}
    </div>
  )
}
