import type { ReactNode } from 'react'
import { Group } from '@mantine/core'
import type { ReaderFootProps } from './barParts'
import {
  AutoScrollButtons,
  ChapterArrow,
  FootPageCount,
  FootScrubber,
  FullscreenButton,
  ShortcutsButton,
  ThumbnailsButton,
  ZoomButtons,
} from './ReaderFootTools'

/**
 * The bottom bar on a phone: the scrubber has a row of its own above the tools (reader-bars.css). It
 * renders first so Tab order matches the rows.
 */
export default function ReaderFootPhone({
  manifest,
  prefs,
  place,
  zoom,
  autoScroll,
  tools,
  settings,
  status,
}: ReaderFootProps & {
  /** Stands above the scrubber. */
  status?: ReactNode
}) {
  const rtl = prefs.direction === 'rtl'
  return (
    <Group className="reader-bar-row" gap="var(--reader-bar-gap)" wrap="nowrap" px="md" h="100%">
      {status}
      <FootScrubber manifest={manifest} rtl={rtl} place={place} />
      <ChapterArrow side="left" rtl={rtl} place={place} />
      <FootPageCount manifest={manifest} prefs={prefs} place={place} />
      <ChapterArrow side="right" rtl={rtl} place={place} />
      <ThumbnailsButton rtl={rtl} tools={tools} />
      {settings}
      <ShortcutsButton rtl={rtl} tools={tools} />
      {prefs.mode === 'vertical' && autoScroll && <AutoScrollButtons rtl={rtl} autoScroll={autoScroll} />}
      <ZoomButtons prefs={prefs} zoom={zoom} />
      <FullscreenButton rtl={rtl} tools={tools} />
    </Group>
  )
}
