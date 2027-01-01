import '../../styles/reader'
import type { ComponentProps, MouseEventHandler, PointerEventHandler, Ref } from 'react'
import { Center } from '@mantine/core'
import ContinuousView from './ContinuousView'
import { HeldPage, type HeldPicture } from './heldPicture'
import PagedView from './PagedView'

export interface StageSurface {
  ref: Ref<HTMLDivElement>
  /** Up and down only. Without it a zoomed or oversized page pans both ways. */
  scroll?: 'vertical'
  onPointerDown: PointerEventHandler<HTMLDivElement>
  onClick: MouseEventHandler<HTMLDivElement>
}

/**
 * The part of the reader the pages are drawn in. Rendered with `key="stage"` in every state of the
 * reader that shows a page: the held picture has to be the same element while a chapter opens and
 * once it has, or it would blink.
 */
export default function ReaderStage({
  waiting = false,
  held,
  rtl = false,
  surface = null,
  strip = null,
  paged = null,
}: {
  /** No page of this chapter yet: the page the last one was left on stands in, or a blank one. */
  waiting?: boolean
  held: HeldPicture | null
  /** The way the pages of a series go, for the picture to make way in. Down in a strip. */
  rtl?: boolean
  /** Null on the end screen, which takes the pages' place. */
  surface?: StageSurface | null
  strip?: ComponentProps<typeof ContinuousView> | null
  paged?: ComponentProps<typeof PagedView> | null
}) {
  return (
    <>
      {surface && (
        <div
          key="surface"
          ref={surface.ref}
          tabIndex={-1}
          className="reader-surface"
          data-scroll={surface.scroll}
          onPointerDown={surface.onPointerDown}
          onClick={surface.onClick}
        >
          {strip ? <ContinuousView {...strip} /> : paged && <PagedView {...paged} />}
        </div>
      )}
      {held && <HeldPage key="held" picture={held} axis={strip ? 'y' : 'x'} toward={rtl && !strip ? -1 : 1} />}
      {waiting && !held && (
        <Center key="waiting" h="100dvh">
          <div className="reader-page-skeleton" aria-hidden />
        </Center>
      )}
    </>
  )
}
