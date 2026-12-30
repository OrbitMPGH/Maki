import { Button } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { IconCheck } from '../../lib/icons'

/**
 * The heading between two chapters of one continuous strip, below the last page of the one above.
 * `pages` is null until the next chapter has its place below; a chapter that cannot be opened says why.
 */
export default function ChapterDivider({
  label: chapterLabel,
  title = null,
  aboveLabel = null,
  pages = null,
  failed = null,
}: {
  label: string
  /** The chapter's own title, when it has one the label does not already say. */
  title?: string | null
  /** The chapter above, named only where finishing it is recorded. */
  aboveLabel?: string | null
  pages?: number | null
  failed?: { hasFile: boolean; seriesId: number } | null
}) {
  const { t } = useLingui()
  return (
    <div className="reader-divider reader-ground-text" data-state={failed ? 'failed' : pages === null ? 'loading' : 'next'}>
      <h2 className="reader-divider-heading">
        <span>
          {!failed ? chapterLabel : failed.hasFile ? t`${chapterLabel} can't be opened` : t`${chapterLabel} has no file here`}
        </span>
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
          <Trans>Loading {chapterLabel}…</Trans>
        </span>
      ) : (
        <span className="reader-divider-line">
          {aboveLabel ? (
            <>
              <IconCheck size={16} aria-hidden />
              <span>
                <Trans>
                  {aboveLabel} read, <Plural value={pages} one="# page" other="# pages" /> below
                </Trans>
              </span>
            </>
          ) : (
            <Plural value={pages} one="# page below" other="# pages below" />
          )}
        </span>
      )}
    </div>
  )
}
