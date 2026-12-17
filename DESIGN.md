---
name: BooSight
description: Why your AI does things. A night-navy desktop app where a yellow ghost reacts to what your AI agents do.
colors:
  rail: "#0B1220"
  night-bg: "#0F1726"
  code-well: "#0A101B"
  panel: "#172236"
  panel-raised: "#1E2A40"
  panel-hover: "#28364F"
  line: "#26344D"
  line-strong: "#3B4C6B"
  text: "#F2F5FB"
  text-dim: "#9DAAC2"
  text-faint: "#71809B"
  ghost-yellow: "#F2D541"
  ghost-yellow-hover: "#F8E270"
  ink: "#16181D"
  ink-dim: "#5A4E12"
  ok: "#4FE3A1"
  ok-soft: "#163A34"
  err: "#FF6B6B"
  err-soft: "#3B2026"
  layer-frontend: "#33D6F5"
  layer-backend: "#FF8C42"
  layer-fullstack: "#C3EA3C"
  layer-infraestructura: "#FF7AA8"
  layer-sin-capa: "#8D9AB2"
  cat-arquitectura: "#6E9BFF"
  cat-codigo: "#57D98A"
  cat-datos: "#2EE6C4"
  cat-dependencia: "#E9B949"
  cat-seguridad: "#FF5A5A"
  cat-rendimiento: "#9BE15D"
  cat-refactor: "#F59ACB"
  cat-configuracion: "#BAC6D8"
typography:
  wordmark:
    fontFamily: "Fredoka"
    fontSize: "32px"
    fontWeight: 600
    lineHeight: 1
  h1:
    fontFamily: "Fredoka"
    fontSize: "29px"
    fontWeight: 500
    lineHeight: 1.28
  h2:
    fontFamily: "Fredoka"
    fontSize: "21px"
    fontWeight: 500
  h3:
    fontFamily: "Nunito, Segoe UI"
    fontSize: "15.5px"
    fontWeight: 800
  stat:
    fontFamily: "Nunito, Segoe UI"
    fontSize: "24px"
    fontWeight: 800
    lineHeight: 1.05
  body:
    fontFamily: "Nunito, Segoe UI"
    fontSize: "14px"
    fontWeight: 400
  reading:
    fontFamily: "Nunito, Segoe UI"
    fontSize: "14.5px"
    fontWeight: 400
  label:
    fontFamily: "Nunito, Segoe UI"
    fontSize: "12.5px"
    fontWeight: 700
  code:
    fontFamily: "Cascadia Mono, Consolas, Courier New"
    fontSize: "13px"
    fontWeight: 400
rounded:
  tag: "11px"
  row: "14px"
  field: "14px"
  card: "18px"
  why-card: "22px"
  sheet: "24px"
  pill: "18px"
spacing:
  xs: "4px"
  sm: "8px"
  md: "12px"
  lg: "16px"
  xl: "20px"
  2xl: "28px"
components:
  button-primary:
    backgroundColor: "{colors.ghost-yellow}"
    textColor: "{colors.ink}"
    rounded: "{rounded.pill}"
    padding: "7px 16px"
    height: "36px"
  button-primary-hover:
    backgroundColor: "{colors.ghost-yellow-hover}"
  button-secondary:
    backgroundColor: "{colors.panel-raised}"
    textColor: "{colors.text}"
    rounded: "{rounded.pill}"
    padding: "7px 16px"
    height: "36px"
  button-secondary-hover:
    backgroundColor: "{colors.panel-hover}"
  button-ghost:
    backgroundColor: "transparent"
    textColor: "{colors.text-dim}"
    rounded: "{rounded.pill}"
    padding: "4px 12px"
  chip:
    backgroundColor: "transparent"
    textColor: "{colors.text-dim}"
    rounded: "{rounded.pill}"
    padding: "3px 12px"
  chip-selected:
    backgroundColor: "{colors.ghost-yellow}"
    textColor: "{colors.ink}"
  input:
    backgroundColor: "{colors.panel-raised}"
    textColor: "{colors.text}"
    rounded: "{rounded.field}"
    padding: "9px 13px"
  card-explanation:
    backgroundColor: "{colors.panel}"
    textColor: "{colors.text}"
    rounded: "{rounded.card}"
    padding: "14px 16px"
  why-card:
    backgroundColor: "{colors.ghost-yellow}"
    textColor: "{colors.ink}"
    rounded: "{rounded.why-card}"
    padding: "18px 24px 22px"
---

# Design System: BooSight

Source of truth in code:
- `Themes/Tradicional.xaml`, `Themes/Oscuro.xaml`, `Themes/Claro.xaml`: colour and elevation tokens, one dictionary per theme.
- `Themes/ThemeManager.cs`: live switching, the Claro layer and category colours, and the title bar.
- `App.xaml`: every shared style.
- `Controls/GhostView.xaml(.cs)`: the ghost.
- `Controls/Motion.cs`: entrances.
- `Models/Layers.cs` and `Models/Categories.cs`: the vivid layer and category colours used by the dark themes.

Platform: native WPF on Windows. The frontmatter tokens are the **Tradicional** theme (the default and the reference); the other two are listed under Colors → Themes. Everything below describes what is built; when the code and this file disagree, fix one of them on purpose.

## Overview

**Creative North Star: "Playful ghost"**

BooSight is a friendly haunting of your AI agents. The developer keeps it open beside a dark IDE for long sessions and glances at it to see what the agent decided and why. The world is a night-navy desk at evening, lit by one highlighter-yellow ghost. The ghost is the product's only mascot and its status light: it listens while the server runs, jumps when an explanation arrives, thinks while an AI works, and sleeps when the server stops.

Personality lives in the ghost, the rounded shapes and the type. The controls stay standard Windows controls a developer already knows: buttons, pills, lists, a tree, tabs, inputs. Dark was chosen from the use scene (beside a dark IDE, often in the evening), not from the category. It is a tinted navy rather than neutral grey, so it does not read as yet another grey dashboard.

**Key Characteristics:**
- Grounds in three depths (rail, ground, raised panels). By default (Traditional) they are night-navy; the user can choose neutral charcoal (Dark) or warm paper (Light).
- One brand colour, ghost yellow `#F2D541`, used only for the ghost, the primary action, selection and the "Why" card.
- Vivid colour carries meaning only: the layer of an explanation (aqua, tangerine, lime, rose), state (green and red).
- Soft geometry: 18px cards, 22–24px sheets, pill buttons, chips and tabs, 14px fields.
- Fredoka for the wordmark and headings, Nunito for everything people read and click, Cascadia Mono for code.

## Colors

The palette is restrained navy plus one committed yellow, with a small set of vivid semantic hues.

### Primary
- **Ghost Yellow** (`#F2D541`): the ghost's body, the primary button, selected filter pills and tabs, the selected card outline, the unread badge, the speech bubble and the "Why" card. Text on it is always **Ink** (`#16181D`, about 13:1).

### Neutral
- **Rail** (`#0B1220`): side rails and bottom action bars; also the Windows title bar (set through DWM).
- **Night** (`#0F1726`): the window ground.
- **Code Well** (`#0A101B`): editor, snippets and diff, sunk one step below the ground.
- **Panel / Raised / Hover** (`#172236` / `#1E2A40` / `#28364F`): cards and sheets, then inputs and inner rows, then hover and selected rows.
- **Line / Line Strong** (`#26344D` / `#3B4C6B`): resting and hovered borders.
- **Text / Dim / Faint** (`#F2F5FB` / `#9DAAC2` / `#71809B`): primary text; secondary text (about 7:1 on Night); line numbers and counts (about 4.5:1 on Code Well).

### Semantic
- **Layers:** Frontend `#33D6F5`, Backend `#FF8C42`, Fullstack `#C3EA3C`, Infraestructura `#FF7AA8`. Each shows as a dot plus label on a 18%-alpha tint of itself. "Sin capa" (`#8D9AB2`) is never shown as a pill on a card.
- **State:** Ok `#4FE3A1` (server listening, AI answer, file added), Err `#FF6B6B` (errors, deleted files, destructive hover); soft fills `#163A34` and `#3B2026` behind them.
- **Categories** are a second, quieter family: a 7px dot inside an outlined pill (text-dim label), never a filled tint. Hues sit away from the layer hues so a card never shows one colour twice: Architecture `#6E9BFF`, Code `#57D98A`, Data `#2EE6C4`, Dependency `#E9B949`, Security `#FF5A5A`, Performance `#9BE15D`, Refactor `#F59ACB`, Configuration `#BAC6D8`, Other `#8D9AB2`. The same dots appear on the category filter chips.

### Named Rules
**The One Yellow Rule.** Yellow means "BooSight", "do this" or "this is selected", nothing else. No yellow decoration, no yellow headings.

**The No Violet Rule.** No violet or lavender anywhere in BooSight's own design. The bluest hue allowed is Arquitectura's `#6E9BFF`.

**The Meaning-Only Vivid Rule.** A vivid hue must encode a layer, a category or a state. Layers get the filled tinted pill; categories only a dot. If removing the colour loses no information, remove it.

### Themes
Three themes share the same world: ghost, Fredoka and Nunito, shapes and motion. Only the colour and elevation layer changes.
- The user picks a theme on first launch, in a picker shown before the main window whenever `AppSettings.Theme` is null. It can be changed later in Setup → 5 · Apariencia.
- Switching is live in every open window. `ThemeManager.Apply` swaps the merged theme dictionary; everything that follows the theme uses `DynamicResource`.
- Every theme defines the same keys.

| Token | Tradicional (default) | Oscuro | Claro |
|---|---|---|---|
| Idea | Night-navy, the original BooSight | Neutral charcoal, no tint, like an IDE | Warm paper and ink, for daytime |
| Rail / Bg / CodeBg | `#0B1220` / `#0F1726` / `#0A101B` | `#121212` / `#181818` / `#101010` | `#EFE8DA` / `#F7F3EA` / `#FFFFFF` |
| Panel / Panel2 / Panel3 | `#172236` / `#1E2A40` / `#28364F` | `#212121` / `#2A2A2A` / `#353535` | `#FFFDF8` / `#F2EDE2` / `#E8E0CF` |
| Line / LineStrong | `#26344D` / `#3B4C6B` | `#2E2E2E` / `#474747` | `#DED5C3` / `#C2B7A0` |
| Text / TextDim / TextFaint | `#F2F5FB` / `#9DAAC2` / `#71809B` | `#EFEFEF` / `#A6A6A6` / `#808080` | `#1F1B15` / `#5C5548` / `#776F61` |
| Accent (fill) / AccentHover | `#F2D541` / `#F8E270` | `#F2D541` / `#F8E270` | `#F2D541` / `#E9C92C` |
| AccentLine (strokes, focus, outline) / AccentText (text) | `#F2D541` / `#F2D541` | `#F2D541` / `#F2D541` | `#9C7400` / `#835F00` |
| Ok / Err | `#4FE3A1` / `#FF6B6B` | `#4FE3A1` / `#FF6B6B` | `#13804F` / `#C2352F` |
| Diff add bg/text · del bg/text | `#123326`/`#C2F5DA` · `#371A22`/`#FFC4C4` | `#15301F`/`#C2F5DA` · `#3A1C1F`/`#FFC4C4` | `#E2F4E8`/`#1C5E38` · `#FCE6E4`/`#8F1F1A` |
| Card shadow | `#03060C` 5/18 @ 0.5 | `#000` 5/18 @ 0.55 | `#4A3C22` 3/14 @ 0.16 |
| Title bar (DWM) | dark, `#0B1220` | dark, `#121212` | light, `#EFE8DA` |
| Syntax colours | BooSight palette, see **The code editor** | same as Tradicional; comment `#8B8B8B` | BooSight palette, darkened for paper |

**Layers and categories on Claro** use darker, more saturated versions so the pill text passes contrast on its tint:
- Layers: Frontend `#06728F`, Backend `#B34A00`, Fullstack `#527200`, Infraestructura `#B01E5C`.
- Categories: Architecture `#2B5BC8`, Code `#188348`, Data `#077E6C`, Dependency `#9A6A00`, Security `#C2352F`, Performance `#4A8010`, Refactor `#AE357D`, Configuration `#5B6370`, Other `#6B675E`.
- The pill tint is 13% alpha on Claro and 18% on the dark themes.
- These are shared, unfrozen brushes whose colour is changed in place when the theme switches.

**The Yellow-on-Paper Rule.** On Claro, ghost yellow is only ever a fill with ink on it. Any yellow that would be text, a thin stroke, the caret or the focus ring uses AccentText or AccentLine (dark amber) instead.

## Typography

**Display Font:** Fredoka (OFL, self-hosted in `Assets/Fonts`, static 400/500/600/700)
**UI Font:** Nunito (OFL, self-hosted, 400/600/700/800), falling back to Segoe UI
**Code Font:** Cascadia Mono, then Consolas

Fredoka's round terminals are the ghost's handwriting; Nunito is a rounded humanist sans that stays legible at 12.5–14.5px in dense lists. Both are referenced as `pack://application:,,,/Assets/Fonts/#Fredoka` and `#Nunito` with `FontWeight` choosing the static file.

**Who does what (Nov 2026 revision):**
- **Fredoka is the brand voice only:** the wordmark, window and page titles (H1, H2), empty-state headlines, and what the ghost "says" (bubble heading, the "Why" label, the theme picker). It never sets data, numbers or headings inside content.
- **Nunito sets everything inside:** text, labels, H3, headings inside the chat and inside AI replies, the usage panel, and every number.

**Why:**
- **Fredoka's figures are proportional.** A "1" is 383 units wide and a "0" is 572, so a big "2 %" or "11.068" looks lumpy and columns don't align. At Bold its counters also close up.
- **Nunito's figures are tabular by default.** All ten digits are 600 units in every weight. The font has no `tnum` feature and doesn't need one: columns of numbers align as shipped. `Typography.NumeralAlignment="Tabular"` is still set on numbers, as intent and in case the face is ever swapped.

### Hierarchy
- **Wordmark** (Fredoka 600, 32px): "BooSight" in the rail only.
- **H1** (Fredoka 500, 29px, line 37px): explanation titles, page titles in Setup, "Latest in…".
- **H2** (Fredoka 500, 21px): window-section titles, empty-state headlines.
- **H3 / Section** (Nunito 800, 15.5px, 28px above and 8px below): "Context", "Decision", "Questions for the AI", the titles of chat cards (files changed, usage panel), theme names. A dim Nunito hint may follow on the same line.
- **Stat** (Nunito 800, about 24px, tight line height): big numbers, such as the usage percentage and request counts.
- **Headings in AI replies** (Nunito 800, relative to the 14.5px reading size): #1 ×1.22, #2 ×1.1, #3 ×1.0, #4+ ×0.93 in text-dim. 16px above #1/#2 and 12px above #3+, 4px below. A heading that opens a reply gets no space above it.
- **Reading** (Nunito 400, 14.5px; 15.5px inside the "Why" card): explanation text.
- **Body / controls** (Nunito, 14px; buttons 700, primary 800).
- **Label** (Nunito 700, 12.5px, text-dim, sentence case): group labels such as "Proyectos", "Archivos", "Permisos".
- **Code** (Cascadia Mono 12–14px; the editor and the diff are 14px): code, paths, URLs, model ids.

### Named Rules
**The Sentence Case Rule.** No forced uppercase or tracked eyebrow labels; group labels are short sentence-case words.

**The Tabular Count Rule.** Numbers are set in Nunito, whose digits are all the same width. Counts, badges and stats also carry `Typography.NumeralAlignment="Tabular"`.

**The Brand-Voice Rule.** Fredoka is for the brand voice, not for data or for headings inside content. If text is a number, a table, a chat card or part of an AI's reply, it is Nunito.

### The chat
- **Rhythm:**
  - Your message starts a turn: 18px above it, a right-aligned bubble with radius 18/18/6/18.
  - An AI reply gets 10px above it.
  - Activity lines ("Read…", "Edited…") form a quiet list: a 5px dot and 12.5px text-dim in Nunito, not mono.
  - BooSight's notices are centred pills, at most 340px wide.
  - Errors use the ErrSoft card.
- **Code in replies:**
  - Inline code is mono in CodeInk on Panel2, not yellow.
  - Fenced code sits in a rounded CodeBg well (12px) with the language and a "Copiar" button, no wrapping, and a horizontal scrollbar when needed.
- **Tables in replies:** each column is sized in proportion to its longest text, so file names don't break mid-word.
- **Command menu:** three aligned columns (command in ink, description, source); the selected row is a surface step. Yellow is only for the command you actually sent.
- **Behaviour:**
  - The mouse wheel always scrolls the conversation, even over a message.
  - A restored conversation opens at its last message.

### The code editor
**Syntax palette.** `Workspace/DarkHighlighting.cs` loads AvalonEdit's own definitions and maps each colour *name* to one of seven roles. Each role reads its colour from the theme (`Syn*` keys). Names that aren't mapped fall back to CodeInk. Weight is normal everywhere except Markdown headings and bold.

| Role (xshd names) | Tradicional / Oscuro | Claro | Contrast on CodeBg (Trad · Osc · Claro) |
|---|---|---|---|
| Keyword: keywords, XML/HTML tags, CSS selectors, Markdown headings | `#FF8F70` coral | `#B83E14` | 8.5 · 8.5 · 5.6 |
| Type: value/reference types, PowerShell variables, CSS `#id`, TS types | `#5ED2E3` cyan | `#0B6E80` | 10.7 · 10.7 · 5.9 |
| String: strings, chars, regex, attribute values | `#A3DE87` green | `#3A7A1C` | 12.1 · 12.1 · 5.3 |
| Number: numbers, true/false/null, constants | `#FF94BE` pink | `#B0285E` | 9.3 · 9.3 · 6.3 |
| Comment: comments, doc comments, block quotes | `#7D8CA6` / `#8B8B8B` | `#7A7263` | 5.6 · 5.6 · 4.8 |
| Method: calls, attribute names, CSS properties, JSON keys, links | `#8DB8FF` blue | `#1F5FC4` | 9.5 · 9.5 · 6.0 |
| Meta: preprocessor, `<?xml?>`, entities, interpolation, inline code | `#D9BC85` sand | `#8A6418` | 10.4 · 10.4 · 5.4 |
| Plain: punctuation, operators, CSS braces | CodeInk | CodeInk | 14.2 · 13.6 · 14.7 |

- **The palette has no violet and no ghost yellow.** Yellow belongs to the brand and the selection, so code never turns yellow. Meta is a muted sand that only marks rare tokens.
- **Comments are the quietest colour** but still pass 4.5:1.
- **Two upstream definitions are patched in code:**
  - Python's number rule is missing a `|`, so it never matched.
  - JavaScript, which also serves TypeScript, gets template literals, async/await and the other TS keywords, and the TS primitive types.

**Editor chrome:**
- **Font:** Cascadia Mono 14px, regular weight.
- **Gutter:**
  - Line numbers in TextFaint with 14px of air on the left.
  - AvalonEdit's dotted separator is hidden, leaving an 18px gap to the code.
- **Current line:** one surface step (`#142036`, `#1F1F1F`, `#F6F0E2`), with no border.
- **Selection:** ghost yellow at 30% on the dark themes and 40% on Claro.
- **Caret:** yellow on the dark themes, ink on Claro.
- **Status bar** (under a hairline):
  - On the left, the language and the completion mode.
  - On the right, "Line N, col. M", then a `Ctrl+Space` keycap (mono 11px, LineStrong border, radius 6) and the word "suggestions".
- **Diff:** 14px mono with 20px rows, the same size as the editor.

**Files (tree and tabs):**
- Lucide-style file icons, 16px with a 1.9 stroke, drawn as geometry (`IcoFolder`, `IcoFolderOpen`, `IcoFileCode`, `IcoFileData`, `IcoFileText`, `IcoFileImage`, `IcoFileDiff`), chosen by `FileIcons.KindFor`.
- The icons are neutral: TextFaint for files and TextDim for folders.
- Folders are no longer bold; the icon tells them apart.
- Expanded folders draw a 1px Line indentation guide under their chevron.
- The tree doesn't scroll sideways. Long names end in an ellipsis and show the full name in a tooltip.
- A diff tab is marked by the diff icon instead of a "Δ" prefix.
- Tab titles are capped at 220px.
- The tree header's refresh is an icon button ("Refresh tree").

## Layout

Every window is a **rail + work areas** shell. A darker left rail holds identity and navigation (ghost and wordmark, or project and files). Work areas sit on the night ground as rounded sheets with 12–20px gutters.

- **Main** (1440×880): rail 264 (ghost, wordmark, server status card with "Seguir en vivo", projects) · list column 430 (filter pills, explanation cards) · reading sheet (24px radius). A top bar over list and detail holds search (flexible, max 420) and the actions, with the primary action at the far right.
- **Workspace** (1500×900): rail 272 (ghost, project, connection, file tree) · code sheet (22px radius, pill tabs) · chat sheet (22px radius). Splitters are invisible 12px gaps that show a 3px grip on hover.
- **Dialogs** (Setup, APIs): content on the ground and a Rail-coloured action bar at the bottom.
- Spacing steps: 4 / 8 / 12 / 16 / 20 / 28. More space above a heading than below it.
- Overlays such as the speech bubble live in an outer grid layer and never take part in layout.

## Elevation & Depth

Depth is surface steps plus one soft offset shadow. Sunken code wells sit below the ground; cards and sheets sit above it.

### Shadow Vocabulary
- **Card shadow** (`DropShadowEffect` #03060C, direction 270°, depth 5, blur 18, opacity 0.5): explanation cards, sheets, Setup cards, the "Why" card.
- **Float shadow** (depth 8, blur 26, opacity 0.6): only the speech bubble.

### Named Rules
**The One Elevation Rule.** An element has a shadow or a border, not both. The exception is the 2px yellow outline, which marks selection, not elevation.

**The No Glow Rule.** Shadows always have a downward offset. No zero-offset coloured halos.

## Shapes

Soft and round everywhere, as in the ghost's dome.

- Tags and pills 11–13px; fields and rows 14px; nav rows 14px; cards 18px; "Why" card 22px; sheets 22–24px; buttons, chips and tabs are full pills (18px at 36px height).
- Focus ring: 2px ghost-yellow rounded rectangle, 3px outside buttons and chips, inset on list rows. It appears only for keyboard focus.
- Icons are drawn geometry (magnifier, close cross, chevrons, check, Lucide file icons), never glyph characters or emoji.

## Components

### Buttons
- **Primary** (ghost yellow, ink, ExtraBold): one per area. Examples: "Conectar proyecto…", "Enviar", "Preguntar", "Guardar".
- **Secondary** (Raised panel, 2px Line border): hover steps to Panel Hover and Line Strong.
- **Ghost** (transparent, text-dim): hover adds a white 9% wash and text colour. The **danger ghost** variant hovers red ("Borrar", "Deshacer todo", "Quitar esta API").
- **Press:** scale 0.96 in 120ms, back in 180ms, quintic ease-out, and only while the mouse is over the button. Keyboard presses do not animate. Disabled is 40% opacity.

### Chips
Filter and permission pills. Resting: transparent with a 2px Line border, text-dim. Hover: Line Strong border and wash. Selected: ghost-yellow fill with ink text. Layer chips carry their layer dot.

### Cards / Containers
- **Explanation card:** Panel, 18px, card shadow, 14×16 padding. It shows the layer pill (hidden for "Sin capa"), an outlined category tag with its dot, a yellow "Nueva" badge when unread, a 15px bold title, and a dim meta line. Hover steps to Raised; selected adds the 2px yellow outline.
- **Reading sheet:** Panel, 24px, card shadow. Order: tags, title, meta, then the **"Why" card** first, then Context, Decision, Alternatives, Trade-offs, Files, Code, Questions.
- **Inner rows** on a sheet (recap rows, questions, change cards) use Raised with no shadow, to avoid stacking a card on a card.

### Inputs / Fields
14px radius, Raised fill, 2px border (Line, then Line Strong on hover, yellow on focus), yellow caret and selection. Placeholders are overlay text that also names the shortcut ("Ctrl+F", "Ctrl+Enter sends", "Enter sends · Shift+Enter, new line").

### Navigation
Rail lists use NavItem rows: text-dim; hover adds a wash; selected is Raised, bold and text colour. The file tree uses the same language at 10px radius (details in **The code editor**). Setup tabs are a yellow segmented pill control.

### BooSight, the ghost (signature component)
`Controls/GhostView` is the app icon's silhouette (dome, wavy hem, oval eyes with highlights) drawn on a 64×70 canvas inside a Viewbox, with a floor shadow. Its `Mood` dependency property has six values:

| Mood | When | Pose and motion |
|---|---|---|
| Idle | Starting up; the workspace header | Still. Blinks every 3.2–6.5s; one blink in three adds a single 3px bob (2.4s) |
| Listening | MCP server running (main rail) | Idle plus a small smile |
| Excited | An explanation arrives | Happy ^^ eyes, open mouth, cheeks. One 0.56s jump with squash on landing, then back to the rest mood after 1.8s |
| Thinking | An AI is working (chat busy strip) | 'o' mouth. Eyes look left, right and up on a 5.2s loop; ±4° sway; 2px float |
| Sleeping | Server stopped | Closed eyes, 82% opacity, tilted −6°. Slow breathing scale; two "z" fade upward |
| Empty | Empty states (no explanations, empty chat, no APIs) | Small smile, eyes glance toward the text; gentle 3px float |

One protagonist per window: never show two animated ghosts at once.

### Motion
- Animate only `RenderTransform` and `Opacity`. Loops run at 30 fps and stop when the control is hidden or unloaded.
- **Entrances** (`Motion.Enter`) are only for things that arrive on their own. A new explanation card slides 10px down and fades in over 240ms; chat messages and change cards rise 6px over 200ms. The easing is quintic ease-out.
- **Speech bubble:** the ghost speaks from directly below itself. The bubble takes the status card's slot (the card is hidden, so nothing reflows) and its tail points at the ghost. Opacity fades in over 180ms; scale 0.94→1 and a 6px drop run over 240ms from the tail. It auto-hides after 5s, pauses while hovered, and fades out in 140ms (exits are faster than entrances). Esc closes it instantly with no animation. When the window is inactive, the taskbar button flashes once.
- **Reduced motion** (`SystemParameters.ClientAreaAnimation == false` or high contrast): ghosts hold their static pose with no blink, float or jump, and entrances are opacity only.
- Nothing animates for keyboard navigation, selection changes, filtering or scrolling.

## Do's and Don'ts

### Do:
- **Do** show the reasoning first: the "Why" card sits right under the title.
- **Do** tie every ghost mood to real state; reuse `GhostView` for new empty states.
- **Do** use ghost yellow only for the brand, the primary action and selection, with ink text on it.
- **Do** keep layers as the only filled, tinted pills; categories get a dot in an outlined pill.
- **Do** keep controls standard and keyboard-first: focus ring, Ctrl+F, Ctrl+Enter, Enter in the tree, Esc to dismiss.

### Don't:
- **Don't** use violet or lavender, gradient text, glows or hard offset shadows.
- **Don't** put a coloured stripe on the left of cards or rows; selection is an outline or a surface step.
- **Don't** show more than one animated ghost per window, or loop the always-visible header ghost.
- **Don't** animate anything triggered by the keyboard or seen dozens of times a minute (selection, filters, scrolling).
- **Don't** use system fonts for headings or Unicode glyphs as icons.
- **Don't** add uppercase eyebrow labels above headings.
