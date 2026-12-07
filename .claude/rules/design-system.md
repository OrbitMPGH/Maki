---
paths:
  - "frontend/src/theme.css"
  - "frontend/src/theme.ts"
  - "frontend/src/theme-context.tsx"
  - "frontend/src/lib/coverTint.ts"
  - "frontend/public/theme-init.js"
  - "frontend/src/components/ui/**"
  - "design-system/**"
  - "scripts/design-system/**"
  - "scripts/frontend/check-design-drift.mjs"
---

# Design system

The Maki design system (a claude.ai Design System artifact, https://claude.ai/artifact/2qxby6RtK7vtNbgb5y86z9) is built from the code by `scripts/design-system/build.mjs` (`npm run ds:build` in `frontend/`). Output goes to `design-system/out/project/`, which is gitignored.

- **Values are never typed into the design system, except in `design-system/tokens.notes.json`.** Colours, radii, weights, type sizes, shadows and layout widths come from `theme.css` custom properties (per theme, light and `[data-accent]` overrides applied), and palettes, Mantine radii, shadows, headings and the primary shade from `theme.ts`. Change the code, rebuild. Spacing, the `mark-*` extra colours and the type-style specimens are literals in `tokens.notes.json` (theme.css has no `--spacing-*`), so those are edited there.
- **A new custom property in `theme.css` needs a usage note** in `design-system/tokens.notes.json` under `usage`, or the build warns (and exits 1). Names matching the build's `SKIP` regex (`mantine-*`, `reader-*`, `z-*`, `font-*`, `ease`, `dur-*`) are exempt. Removing one leaves a stale note, which also warns. Motion variables (`--ease`, `--dur-*`) have no token family; their notes live under `motion` and the build writes them into the README's Motion section.
- **Colour values the design system can read:** hex, `rgb()`/`rgba()`, `var(--other)` aliases, and the sRGB mixes used for ground tints and translucent colours. The build resolves `color-mix(in srgb, #hex N%, var(--x))` and `color-mix(in srgb, var(--x) N%, transparent)` against each preset. Other colour expressions warn.
- **`components/bundle.css` is generated:** `design-system/preview.css` (page basics and what Mantine draws at runtime) followed by the theme.css rules for the preview components, with Mantine's runtime variables mapped onto tokens. A preview that needs a new class from theme.css may need its prefix added to `CLASSES` in the build script. Never edit `out/`.
- **Hand-written parts** live in `design-system/`: `README.md` (brand book; `{{REF}}` and `{{MOTION}}` are filled in by the build), `components/<Name>/README.md` and `preview.html`, `components/index.d.ts`, `assets/*/README.md`. A new component in `components/ui/` gets a folder there.
- **Preview icons** use `<svg data-icon="IconName" data-size="16"></svg>`. The build inserts the app's path from `frontend/src/lib/icons.tsx`, including its bold variant below 14px where available. The size defaults to 16px.
- **Don't publish on every frontend change.** Most commits touch nothing the design system shows. Each build ends by comparing against `design-system/published.json` (the last publish) and lists changed, added and removed tokens and the files that differ; "nothing has changed" means there is nothing to publish. Publish at a release or before handing the design system to someone, not per commit.
- **Publishing:** publish the files the build lists under `design-system/out/project/` to the artifact as its type's `SKILL.md` describes (read `project/design-system.json` first, set its `lastChange`, send it last). Icons and logos are uploads recorded in that index, not files in the repo. Build from a committed tree so the README names a commit rather than "uncommitted changes". Then run the build with `--mark-published` and commit the updated `published.json`.
