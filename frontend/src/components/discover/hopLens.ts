import { t as now } from '@lingui/core/macro'
import {
  IconArrowBarToDown,
  IconCircleCheck,
  IconFeather,
  IconIntersect,
  IconThumbUp,
  type Icon,
} from '../../lib/icons'
import type { HopLens } from '../../api/rabbitHole'
import type { TrailStop } from './hopTrail'

export const LENS_GLYPH: Record<HopLens, Icon> = {
  feel: IconIntersect,
  votes: IconThumbUp,
  finished: IconCircleCheck,
  deeper: IconArrowBarToDown,
  author: IconFeather,
}

/** The card's two-word caption for where a pick came from. */
export function lensCaption(lens: HopLens): string {
  switch (lens) {
    case 'feel':
      return now`Same feel`
    case 'votes':
      return now`Reader pick`
    case 'finished':
      return now`Also finished`
    case 'deeper':
      return now`Deeper cut`
    case 'author':
      return now`Same author`
  }
}

export function lensChipLabel(lens: HopLens, author: string | null): string {
  switch (lens) {
    case 'feel':
      return now`Same feel`
    case 'votes':
      return now`Readers recommend`
    case 'finished':
      return now`Readers also finished`
    case 'deeper':
      return now`Deeper cuts`
    case 'author':
      return author ? now`More by ${author}` : now`Same author`
  }
}

/** The band's kicker for a stop reached by a hop: the reason, with the stop it came from. */
export function hopReason(stop: TrailStop): { Glyph: Icon; text: string } | null {
  const { lens, from } = stop
  if (!lens || !from) return null
  const Glyph = LENS_GLYPH[lens]
  switch (lens) {
    case 'feel':
      return { Glyph, text: now`Same feel as ${from}` }
    case 'votes':
      return { Glyph, text: now`Readers of ${from} recommend this` }
    case 'finished':
      return { Glyph, text: now`Readers of ${from} also finished this` }
    case 'deeper': {
      return { Glyph, text: now`Like ${from}, less known` }
    }
    case 'author': {
      const author = stop.author
      return { Glyph, text: author ? now`Also by ${author}` : now`Same author as ${from}` }
    }
  }
}
