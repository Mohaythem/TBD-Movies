# TBD Movies — Design System (`DESIGN.md`)

> Single source of truth for **TBD Movies** visual identity, tokens, spacing, typography, motion, RTL behavior, and locked product UX decisions.
> Applies to the **WinUI 3 (.NET 10) desktop app** (`TBDMovies_WinUI3/src/TBDMovies.UI/Resources/ThemeResources.xaml` & `Styles.xaml`) and any companion web/marketing surfaces.

---

## 1. Visual Direction & Philosophy

- **Atmosphere:** Calm, private, cinema-grade dark slate navy (`#18222D`) with optional peripheral **Kyoto Rain** GPU ambiance — never flashy, never cluttered, never fighting poster artwork.
- **Dark-Only + HighContrast:** TBD Movies intentionally ships **Dark** (default) and Windows **HighContrast** only. Light and Slate theme switchers are permanently excluded so every surface, scrim, badge, and poster placeholder is tuned to one coherent dark contrast hierarchy.
- **Zero-Border Tonal Hierarchy:** Avoid `1px` card outlines and hairline divider lines. Separate content with **pure pixel spacing** (`2 / 4 / 8 / 16 / 24 / 32`) and subtle tonal surface elevation (`#18222D` → `#202B35` → `#243242`).
- **Solid Details Heroes:** Movie and TV Details hero sections stay on solid surfaces (no noisy backdrop imagery behind titles or action buttons) to guarantee effortless readability in both English and Arabic.
- **Calm, Contextual UI:** Always-open cards inside dedicated tabs (no collapsed `Expander` walls), contextual strips shown only when relevant (e.g., TV *Continue Watching* only after watching ≥1 episode), and inline `InfoBar` feedback with actionable buttons inside the originating card.

---

## 2. Color Tokens (Dark Palette & Contrast)

Canonical XAML source: `TBDMovies_WinUI3/src/TBDMovies.UI/Resources/ThemeResources.xaml`.

### Surfaces (Elevation Ramp)

| Role | Token (`ThemeResource`) | Hex | Rationale |
|---|---|---|---|
| **App Canvas** | `ApplicationPageBackgroundThemeBrush` | `#18222D` | Deep slate navy; warmer and calmer than pure `#000000`, reduces eye strain and lets colorful posters pop. |
| **Card Surface** | `CardBackgroundFillColorDefaultBrush` | `#202B35` | +1 tonal step above canvas; defines borderless cards without needing `1px` strokes. |
| **Secondary Card** | `CardBackgroundFillColorSecondaryBrush` | `#232E3A` | Subtle lift for active filter bars and nested callouts. |
| **Control / Tile Fill** | `ControlFillColorDefaultBrush` | `#243242` | Opaque dark fill for `SubtleControlButtonStyle` and nested stat tiles; prevents ambient Kyoto Rain glow from bleeding through buttons. |
| **Control Hover** | `ControlFillColorSecondaryBrush` | `#2B3A4B` | Clear hover feedback without harsh borders. |
| **Control Pressed** | `ControlFillColorTertiaryBrush` | `#324355` | Tactile pressed depth. |
| **Dialog Canvas** | `ContentDialogBackground` | `#18222D` | Matches app canvas; top overlay `#1B2632`. |

### Typography & Ink (WCAG AA+ Verified Against `#18222D` / `#202B35`)

| Role | Token | Hex | Contrast on `#202B35` | Usage |
|---|---|---|---|---|
| **Primary Text** | `FigmaTextPrimaryBrush` | `#F5F7FA` | **~13.8 : 1** (AAA) | Headings, titles, primary labels. |
| **Secondary Text** | `FigmaTextSecondaryBrush` | `#C4CED9` | **~9.2 : 1** (AAA) | Body copy, subtitles, descriptions, counts. |
| **Tertiary Text** | `FigmaTextTertiaryBrush` | `#96A4B5` | **~5.5 : 1** (AA) | Metadata captions, hints, timestamps. |
| **On-Artwork Text** | `LandscapeCardTextBrush` | `#F8F9FB` | Over `#FA000000` scrim | Landscape card titles over bottom gradient scrim. |
| **On-Accent Text** | `TextOnAccentFillColorPrimaryBrush` | `#FFFFFF` | **~4.6 : 1** (AA) | Accent CTA button labels. |

### Brand Accent & Semantic States

| Role | Token | Hex | Rationale |
|---|---|---|---|
| **Primary Accent** | `AccentFillColorDefaultBrush` | `#0078D4` | Native Windows 11 Fluent blue for primary CTAs (`Play`, `Update now`, active tab pills). |
| **Accent Hover / Press** | `AccentFillColorSecondaryBrush` / `Tertiary` | `#0067C0` / `#005FB8` | Smooth stepped darkening on pointer interaction. |
| **Accent Text / Icon** | `AccentTextFillColorPrimaryBrush` | `#60CDFF` | High-contrast sky blue (**~8.3 : 1** on `#202B35`) for links, KPI icons, and focus highlights. |
| **Success Badge** | `BadgeSuccessForegroundBrush` / Fill | `#34D399` / `#1F34D399` | Local availability, connected integrations, completed sync. |
| **Caution / Offline** | `BadgeCautionForegroundBrush` / Fill | `#FBBF24` / `#1FFBBF24` | Offline external drives, review-needed matches, reclaimable storage. |
| **Danger / Destructive** | `DangerControlBackgroundBrush` / Text | `#14FF99A4` / `SystemFillColorCriticalBrush` | Clear destructive affordance without heavy red box borders. |

### Kyoto Rain Ambient Backdrop Palette (`AmbientRainBackdrop.cs`)
- **Paper Lantern Glow:** `#FFDFA3` → `#F5A542` → `#C96520` (flicker opacity capped at `0.58–0.74` so foreground text and buttons always win contrast).
- **Sakura Blossoms & Petals:** `#F3B4C4`, `#FFDBE6`, `#E99CB3` (low alpha, drifting along the non-title outer margin).
- **Rain & Ripples:** Cool `#B9D0EF` and warm `#F5B869` streaks angled symmetrically with layout direction.
- **Side-Awareness Rule:** Rendered in physical screen coordinates (`FlowDirection="LeftToRight"`): lanterns, eave, sakura branch, and puddle ripples appear **strictly on the right margin in LTR (English)** and **strictly on the left margin in RTL (Arabic)** so page titles are never obstructed.

---

## 3. Spacing Scale (Strict 2 / 4 / 8 / 16 / 24 / 32 Grid)

Never invent ad-hoc odd spacing values (like `6`, `10`, `14`, `18`, `20`). Every margin, padding, and `StackPanel.Spacing` follows the strict power-of-two scale:

| Token | Value (`epx`) | Semantic Usage |
|---|---|---|
| `space-2xs` | `2` | Label + caption tightly coupled pairs inside a single settings/stat row. |
| `space-xs` | `4` | Icon + label inside pills/badges; stacked metadata lines. |
| `space-sm` | `8` | Related controls in a toolbar, chip gaps, tight list row gaps (`StatBarItemsPanel`). |
| `space-md` | `16` | Default card padding (`BorderlessCardStyle`), rows inside a card, grid gutters (`ColumnSpacing="16"`). |
| `space-lg` | `24` | Sibling cards/groups, page horizontal padding (`PageContentPadding`: `24,24,24,32`), floating Back-to-Top margin. |
| `space-xl` | `32` | Major top-level sections (`HomePage`, `SettingsPage` groups), generous page bottom breathing room. |

---

## 4. Radii, Containers & Card Geometry

| Element | Radius / Size | Rationale |
|---|---|---|
| **Cards & Sections** | `CornerRadius="8"` (`BorderThickness="0"`) | Soft, modern Fluent geometry with zero border stroke. |
| **Buttons & Inputs** | `CornerRadius="6"` (`MinHeight="36"`, `Padding="14,6"`) | Distinguishes interactive controls from `8px` container surfaces. |
| **Keycaps & Mini Badges** | `CornerRadius="4"` (`BorderThickness="0"`) | Compact keyboard shortcut chips (`Ctrl + K`) and artwork badges. |
| **Floating Back-to-Top** | `40×40`, `CornerRadius="20"` | Circular pill in bottom-trailing corner (`Margin="24"`, visible when `VerticalOffset > 320`). |
| **Poster Cards (Responsive)** | `180–220 epx` wide, exact `2:3` aspect (`1.5×`) | Computed via `LibraryPosterLayout.Calculate(available)` in both **Library** and **My Lists** so rows fill edge-to-edge with zero half-card gap. |
| **Compact Horizontal Cards** | `320–420 × 200 epx` (`96×144` inset poster) | Dense metadata browsing without sacrificing artwork. |
| **Page Content Max Width** | `1040 epx` (Settings, Stats, Check Library, Ops Log) | Keeps reading/form lines comfortable; **Home**, **Library**, and **My Lists** intentionally run full-width. |

---

## 5. Typography & Arabic (RTL) Rules

- **Line Height & Arabic Diacritics:** Always pair `LineHeight` (`18–22`) with `LineStackingStrategy="MaxHeight"` (`Styles.xaml`) so Arabic ascent/diacritics (*shadda*, *tanween*) are never clipped flat at the top of captions.
- **Type Ramp:**
  - Page Title: `TitleTextBlockStyle` (WinUI ramp)
  - Section Heading: `SubtitleTextBlockStyle` / `SharedDetailsHeadingStyle` (`16px SemiBold`)
  - Card / Row Title: `CardTitleStyle` (`14px SemiBold`, `LineHeight="20"`, `MediaCardTitleHeight="40"` for 2-line alignment)
  - Body / Overview: `SharedDetailsOverviewStyle` (`14px`, `LineHeight="22"`)
  - Caption / Metadata: `SecondaryCaptionTextStyle` / `TertiaryCaptionTextStyle` (`12px`, `LineHeight="18"`)
- **RTL File Paths & Versions (Critical Invariant):** Any `TextBlock` displaying a filesystem path or version string (`FlowDirection="LeftToRight"`) inside a stretched container **must** set `HorizontalAlignment="Left"` (which resolves to the leading/right edge in an RTL parent) so it aligns cleanly underneath its Arabic label rather than jumping to the far left.
- **Culture-Invariant Machine Strings:** Format/parse all machine-readable timestamps (backups, update check throttle, logs) with `CultureInfo.InvariantCulture` so Arabic Windows Hijri calendars never corrupt timestamps.

---

## 6. Motion Language (`MotionHelper.cs`)

All animations run purely on the **GPU Composition layer** (`ElementCompositionPreview`) and automatically short-circuit when Windows `UISettings.AnimationsEnabled` is `false`:

- **Unified Calm Page Transition:** Fast, quiet fade + gentle vertical settle (`AnimatePageEntrance`) across **all** pages (no flying connected-poster animations across pages — intentionally removed in `v1.1.0.13` to keep daily browsing fast and calm).
- **Card Hover & Press:** Subtle `1.03×` hover lift + `0.98×` press feedback via `MotionHelper.AttachHoverLift` (ensure scrollable grids have top padding `≥ 10px` so lifted tops never clip).
- **Micro-Feedback:** Quick tactile scale pulse (`AnimatePulse`) on Favorite, Watchlist, Mark Watched, and Rating save; directional slide (`AnimateDirectionalSlideIn`) on TV season switches and movie collection navigation; smooth modal entrance on Quick Search (`Ctrl + K`).
- **Scrolling Headers:** **Library** and **My Lists** host their page headers inside `GridView.Header` so headers scroll naturally with posters (preserving 100% `ItemsWrapGrid` virtualization), paired with the floating **Back-to-Top** button and `VerticalOffset = 0.0` preservation on recent-item return.

---

## 7. Iconography, Keyboard, Dialogs & States

- **Iconography Discipline:** Use **Segoe Fluent Icons** (`FontIcon` / `SymbolIcon`) exclusively — never raw emoji glyphs for UI chrome. Standard sizes: `14px` (inline badges/captions), `16px` (buttons and navigation items), `20px` (section headers and floating Back-to-Top). Every icon-only button must set both `AutomationProperties.Name` and `ToolTipService.ToolTip`.
- **Keyboard Focus & Navigation:** Preserve native WinUI focus visuals (`UseSystemFocusVisuals="True"`); never strip focus rings. Keep full keyboard navigation (`Tab`, `Esc`, `Ctrl + K` Quick Search, and `NavigationView.BackRequested`) working across every page.
- **Serialized Modal Dialogs:** All modal confirmations and inputs use `ContentDialog` serialized through `ContentDialogCoordinator` (never raw `await dialog.ShowAsync()` or custom overlay panels) so competing dialogs can never crash WinUI.
- **Offline Drives, Destructive Spacing & Feedback:** Clearly distinguish **Offline External Drives** (amber caution badge, non-destructive) from **Missing Files** (critical state). Maintain at least `8px` spacing between destructive actions and primary CTAs, and surface file-producing or error outcomes inline via `InfoBar` (with actionable buttons such as `Open Folder` or `Retry`) inside the originating card.
- **Accessibility Verification:** Run **Accessibility Insights for Windows** (FastPass) on new or redesigned pages to verify contrast, keyboard reachability, and HighContrast parity.

---

## 8. Locked Scope Guardrails (Never Violate)

- **Permanently Excluded Features:** Never introduce Cast/Director, Trailers, Age Rating / Content Certification, "Where to Watch" streaming providers, or Similar / Recommended titles.
- **Rating Scales:** Personal ratings are edited/displayed on a `0.5–5.0` `Slider` (stored as `1..10` integers for Trakt parity); TMDB community ratings remain `/ 10`.
- **Accessibility:** Maintain full Windows **HighContrast** brush fallbacks in `ThemeResources.xaml`, keyboard navigation, and `AutomationProperties.Name` on icon-only buttons.
