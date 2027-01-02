#!/usr/bin/env python3
"""
Makes the title font in frontend/src/fonts/ from @fontsource-variable/bricolage-grotesque.

Bricolage Grotesque has three axes: optical size, width and weight. All three together are 129 KB for
Latin, more than the boot budget leaves. This keeps two:

- opsz, 21 to 64. It follows the letter size by itself (font-optical-sizing: auto) and carries the
  width with it: the text cut at full width up to 21 px, the display cut at 84% width by 64 px. In
  between, a line is as long as the full font sets it at 90% width (24 px) or 84% (32 and 42 px).
- wght, 600 to 800.

Kerning is rounded to KERN_STEP units of 1000, which is a tenth of a pixel at 50 px and saves 12 KB.

Run it from anywhere, after `npm ci` in frontend/:

    pip install fonttools==4.66.1 brotli==1.2.0
    python scripts/frontend/build-title-font.py

A second run with the same versions gives the same bytes.
"""
import shutil
from pathlib import Path

from fontTools import subset
from fontTools.designspaceLib import AxisDescriptor, DesignSpaceDocument, SourceDescriptor
from fontTools.ttLib import TTFont
from fontTools.varLib import build, instancer

ROOT = Path(__file__).resolve().parents[2]
PACKAGE = ROOT / 'frontend/node_modules/@fontsource-variable/bricolage-grotesque'
OUT = ROOT / 'frontend/src/fonts'

SUBSETS = ('vietnamese', 'latin-ext', 'latin')
FEATURES = ['ccmp', 'locl', 'kern', 'mark', 'mkmk', 'tnum', 'pnum']
WEIGHTS = (600, 800)
KERN_STEP = 4

TEXT_CUT = {'opsz': 14, 'wdth': 100}
DISPLAY_CUT = {'opsz': 64, 'wdth': 84}
# Letter size in px, and how far the letters are from the text cut (0) to the display cut (100).
CUT_BY_SIZE = [(21, 0), (24, 48), (32, 78), (42, 86), (64, 100)]


# Stands in for a big title until its font arrives: Onest, scaled to about the same line length.
# With plain Onest a third of long titles lost a line when the font came in.
FALLBACK = '''
/* title-fallback */
@font-face {
  font-family: 'Title Fallback';
  font-style: normal;
  font-display: swap;
  font-weight: 100 900;
  size-adjust: 82%;
  src: url('@fontsource-variable/onest/files/onest-latin-wght-normal.woff2') format('woff2-variations');
  unicode-range: U+0020-007E,U+00A0-00FF,U+2013-2014,U+2018-201D,U+2026;
}
'''


def round_kerning(font):
    for lookup in font['GPOS'].table.LookupList.Lookup:
        for table in lookup.SubTable:
            table = getattr(table, 'ExtSubTable', table)
            if type(table).__name__ != 'PairPos':
                continue
            if table.Format == 1:
                values = [pair.Value1 for group in table.PairSet for pair in group.PairValueRecord]
            else:
                values = [cell.Value1 for row in table.Class1Record for cell in row.Class2Record]
            for value in values:
                if hasattr(value, 'XAdvance'):
                    value.XAdvance = round(value.XAdvance / KERN_STEP) * KERN_STEP


def master(source, location):
    font = TTFont(source, recalcTimestamp=False)
    options = subset.Options(layout_features=FEATURES, name_IDs=['*'], notdef_outline=True)
    subsetter = subset.Subsetter(options)
    subsetter.populate(unicodes=font.getBestCmap())
    subsetter.subset(font)
    font = instancer.instantiateVariableFont(font, location)
    round_kerning(font)
    return font


def title_font(source):
    space = DesignSpaceDocument()
    size, weight = 'Optical Size', 'Weight'
    space.addAxis(AxisDescriptor(
        tag='opsz', name=size, minimum=CUT_BY_SIZE[0][0], default=CUT_BY_SIZE[-1][0], maximum=CUT_BY_SIZE[-1][0],
        map=CUT_BY_SIZE,
    ))
    space.addAxis(AxisDescriptor(tag='wght', name=weight, minimum=WEIGHTS[0], default=WEIGHTS[1], maximum=WEIGHTS[1]))
    for cut, place in ((DISPLAY_CUT, 100), (TEXT_CUT, 0)):
        for wght in reversed(WEIGHTS):
            space.addSource(SourceDescriptor(
                font=master(source, {**cut, 'wght': wght}),
                location={size: place, weight: wght},
            ))
    font, _, _ = build(space)
    font.recalcTimestamp = False
    return font


def main():
    OUT.mkdir(exist_ok=True)
    # The package's own rules, so family, unicode-range and font-display stay as they were.
    css = (PACKAGE / 'index.css').read_text(encoding='utf-8')
    for name in SUBSETS:
        font = title_font(PACKAGE / f'files/bricolage-grotesque-{name}-standard-normal.woff2')
        font.flavor = 'woff2'
        file = f'bricolage-grotesque-{name}-title-normal.woff2'
        font.save(OUT / file)
        print(f'{file}: {(OUT / file).stat().st_size} bytes')
        css = css.replace(f'./files/bricolage-grotesque-{name}-wght-normal.woff2', f'./{file}')
    css = css.replace('font-weight: 200 800;', f'font-weight: {WEIGHTS[0]} {WEIGHTS[1]};')
    header = '/* Written by scripts/frontend/build-title-font.py. */\n'
    (OUT / 'bricolage-grotesque.css').write_text(header + css.strip() + '\n' + FALLBACK, encoding='utf-8', newline='\n')
    shutil.copyfile(PACKAGE / 'LICENSE', OUT / 'OFL.txt')


if __name__ == '__main__':
    main()
