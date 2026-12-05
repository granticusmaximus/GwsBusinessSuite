# Slate blue colour scheme (04-12-26)

Grant chose slate blue as the app-wide lead colour, after reviewing two options (one amber; amber
plus slate blue) on the "Colour Scheme Options" review page. His answers: slate blue leads every
accent use; amber stays only as a small highlight (the active rail and nav marker) and the warning
status; Overwatch moves to slate blue too.

## Tokens

- Admin (app.css): `--gws-sidebar-accent` dark #7fa3d9 / light #3d5f8f, hover #96b4e2 / #304c74,
  `--gws-accent-contrast` #0f1720 / #ffffff, `--gws-highlight` #f59e0b / #b45309,
  `--gws-focus-color` slate, `--bs-primary` and `--bs-link-*` slate, info status slate.
- Overwatch (tactical-globe.css): `--ow-accent` #7fa3d9 (standard/satellite looks #6f9be0),
  ink #dbe6f5, muted #7a8ca8, blue-black glass; the Holo globe and Mac renderer constants
  (OverwatchMapLook, NativeShapes) move with it. Status tones (orange, red, yellow, ok-green) stay.
- Public site (public-site.css, cms-public.css): `--accent` / `--cms-accent` #4f72a8, white text
  on the accent, warnings as their own amber token. New CMS sites default to #4f72a8.

## Progress

- [x] Tokens switched in all three sheets; 379 hard-coded accents replaced with tokens across
  42 files (color-mix on the accent for translucent uses, so a site theme's custom accent still
  applies). Colour data (pickers, palettes, cursor colours) kept as hex.
- [x] Globe script reads the accent token; Holo look, Mac marker tones and their tests updated.
- [x] Sentinel chart palette leads with slate blue, amber second.
- [x] Guard test `Stylesheets_ShouldTakeAccentColoursFromTokens` fails on any retired accent hex
  outside token definitions.
- [x] Production data: migration SetPublicSiteSlateAccent moves grantwatson-dev from amber to
  slate blue (AccentColorHex and an amber Accent token), only while it still has the amber the
  01-12-26 migration gave it, following that migration's pattern. Other sites and chosen colours stay.
- [x] Native Mac screens (splash, loading, offline, capture, SentinelGPT) switched to slate;
  the awaiting-confirmation border keeps amber as the highlight. UI_DESIGN_SYSTEM.md updated.
- [x] Neutral greys (04-12-26): the 148 hard-coded stone greys in app.css and seven scoped
  stylesheets now come from one --gws-stone-50…900 scale at the top of app.css; no colour changed.
  Guard: AdminStylesheets_ShouldTakeNeutralGreysFromTheStoneScale. The public site keeps its own
  tokens (public-site.css, cms-public.css).
- [x] Mac app (04-12-26, Grant): every Button gets FilledButtonHandler (no Mac bezel), so a set
  colour fills the whole button; the palette's PrimaryDark was still amber #D97706 (dark-mode
  buttons) and is now #7FA3D9 with #0F1720 text in both themes; Capture/Voice Notes buttons and
  checkboxes (#2563EB), the SentinelGPT link text (#0B93F6), the user chat bubble and main-page
  borders (amber-brown) moved to slate; the app icon, splash, Touch ID image and Android colours
  are slate. Toolbar icons are template images macOS tints itself. Amber stays only on the
  awaiting-confirmation border (NativeSessionClient). Guard: MacAppDesignGuardTests.
- [x] Every app's icon (04-12-26, Grant): SVG sources in branding/icons, rendered by
  scripts/render-icons.sh (headless Chromium + iconutil) into the four workspace .icns files, the
  Sentinel menu bar AppIcon set (was the default .NET placeholder), the web clipper icons and the
  web app/home screen icons and favicon.png. Same designs, slate kit colours: #9DB9E6→#4F72A8 shapes,
  #DBE6F5 light strokes, #1D2B44→#0F1720 backgrounds, amber #F59E0B only as the small accent.
  favicon/logo/logo-mark recoloured the same way; the Mac app icon and splash backgrounds and the
  PWA launch background are #0F1720. Guard: MacAppDesignGuardTests.AppIconSources_ShouldUseTheSlateKit.
  After `open gws`, `killall Dock` refreshes cached Dock icons.
