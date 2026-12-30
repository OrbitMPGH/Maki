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

/** The bottom bar on a wide screen: one row, the scrubber between the chapter arrows. */
export default function ReaderFootDesk({ manifest, prefs, place, zoom, autoScroll, tools, settings }: ReaderFootProps) {
  const rtl = prefs.direction === 'rtl'
  return (
    <Group className="reader-bar-row" gap="var(--reader-bar-gap)" wrap="nowrap" px="md" h="100%">
      <ChapterArrow side="left" rtl={rtl} place={place} />
      <FootScrubber manifest={manifest} rtl={rtl} place={place} />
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
