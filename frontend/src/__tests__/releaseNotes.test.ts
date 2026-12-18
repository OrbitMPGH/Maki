import { describe, expect, it } from 'vitest'
import { nestListItems, parseReleaseNotes } from '../lib/releaseNotes'

describe('parseReleaseNotes', () => {
  it('drops HTML comments, single and multi-line', () => {
    expect(parseReleaseNotes('## Discover\n\n<!-- screenshot -->\n\nText <!-- note --> here.\n<!--\nhidden\n-->')).toEqual([
      { kind: 'heading', level: 2, text: 'Discover' },
      { kind: 'paragraph', text: 'Text  here.' },
    ])
    expect(parseReleaseNotes('Kept.\n<!-- unclosed\nGone.')).toEqual([{ kind: 'paragraph', text: 'Kept.' }])
  })

  it('reads the shapes a Maki release body uses', () => {
    const body = [
      '# Release v0.40.0',
      '',
      'https://github.com/user-attachments/assets/bd75f2a5-ba77-4b91-8cbd-7b42e8f9a24b',
      '',
      '## Library',
      '',
      '- **Edit chapters by hand** (#221), for when:',
      '  - Select chapters and choose Edit chapter.',
      '  - Renumber keeps the gaps.',
      '- Imports use 7-Zip.',
      '',
      '![Renumbering](https://raw.githubusercontent.com/OrbitMPGH/Maki/x/renumber.webp)',
      '![Not https](http://example.test/a.webp)',
    ].join('\r\n')

    expect(parseReleaseNotes(body)).toEqual([
      { kind: 'heading', level: 1, text: 'Release v0.40.0' },
      { kind: 'video', src: 'https://github.com/user-attachments/assets/bd75f2a5-ba77-4b91-8cbd-7b42e8f9a24b' },
      { kind: 'heading', level: 2, text: 'Library' },
      {
        kind: 'list',
        items: [
          { depth: 0, text: '**Edit chapters by hand** (#221), for when:' },
          { depth: 1, text: 'Select chapters and choose Edit chapter.' },
          { depth: 1, text: 'Renumber keeps the gaps.' },
          { depth: 0, text: 'Imports use 7-Zip.' },
        ],
      },
      { kind: 'image', alt: 'Renumbering', src: 'https://raw.githubusercontent.com/OrbitMPGH/Maki/x/renumber.webp' },
      { kind: 'paragraph', text: '![Not https](http://example.test/a.webp)' },
    ])
  })

  it('nests deeper bullets under the item before them', () => {
    expect(
      nestListItems([
        { depth: 0, text: 'a' },
        { depth: 1, text: 'a1' },
        { depth: 2, text: 'a1x' },
        { depth: 1, text: 'a2' },
        { depth: 0, text: 'b' },
      ]),
    ).toEqual([
      {
        text: 'a',
        children: [
          { text: 'a1', children: [{ text: 'a1x', children: [] }] },
          { text: 'a2', children: [] },
        ],
      },
      { text: 'b', children: [] },
    ])
  })
})
