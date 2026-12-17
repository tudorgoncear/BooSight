# Product

<!-- impeccable:product-schema 1 -->

> Written without an interview (the session that created it had no way to ask the user). Every line marked *(inferred)* comes from the README, the code and the redesign brief, not from the user's own words. Confirm or correct them.

## Platform

windows-desktop (WPF, .NET 10). None of `web` / `ios` / `android` / `adaptive` applies; native Windows controls and keyboard conventions are the baseline.

## Users

A developer (the first users are Spanish-speaking) who works with AI coding agents such as Claude Code, Codex, Cursor or Copilot. BooSight sits in a window beside the IDE while an agent works, and the developer glances at it to understand what the agent decided and why. *(inferred from the README and the code)*

## Product Purpose

BooSight makes AI agents explain the *why* behind each architecture and code decision while they work. Agents connect to BooSight's embedded MCP server (`http://localhost:5199/mcp`) or its HTTP API and call `explain_decision`; the developer reads the explanations live, filters them by project, layer and category, and asks follow-up questions that the agent answers later. Success: the developer understands, and can question, every decision the agent made, not just the diff.

The second job: "Open project…" opens a workspace (file tree, code editor with tabs, chat with Claude Code CLI, Ollama models or OpenAI-compatible APIs). Each AI turn shows the files it changed, with a diff and undo.

## Positioning

The explanation is the product: decision, context, reasoning, rejected alternatives and trade-offs, written by the agent at the moment it decides, and answerable later through questions. A diff viewer or chat log shows *what* changed; BooSight shows *why*. *(inferred)*

## Operating Context

- Runs locally on Windows, usually beside a dark-themed IDE, for long sessions. *(inferred)*
- Data in `%LocalAppData%\BooSight\` (`explicaciones.json`, `settings.json`).
- "Connect project…" writes `CLAUDE.md`, `AGENTS.md`, `.mcp.json` and `.claude/settings.local.json` into the chosen project.
- `BooSight.exe --export` produces `CONECTAR-BOOSIGHT.html`, a guide for AIs; `--open <folder>` opens a workspace.

## Capabilities and Constraints

- Layers: frontend, backend, fullstack, infrastructure (plus "no layer"). Categories: architecture, code, data/DB, dependency, security, performance, refactor, configuration, other.
- Questions are answered asynchronously, the next time the agent consults BooSight.
- API keys are stored encrypted with the Windows user account (DPAPI).
- One instance only (the port is shared).

## Brand Commitments

- Name: **BooSight**. Icon: a round highlighter-yellow ghost (`#F2D541`) with an ink outline (`#16181D`), two oval eyes with highlights.
- UI copy is written in English in the code and translated to Spanish (`Assets/i18n/es.json`); controls name their action plainly.
- Direction chosen by the user for the app UI (Nov 2026), in their words: "Playful ghost: more character and personality: rounded shapes, the ghost as the star (it reacts when a new explanation arrives or when the AI works), livelier colours per layer, purposeful micro-animations."
- No violet or lavender anywhere in the product's own design.
- `Assets/ai-guide.template.html` keeps its own "notebook" style; it is a separate artifact for AIs.

## Evidence on Hand

Real explanations live in the user's local data; no screenshots, testimonials or metrics exist. Do not invent any.

## Product Principles

1. The why comes first: the reasoning is the most prominent thing on an explanation. *(inferred)*
2. Glanceable beside the IDE: state (new explanation, AI working, server down) must read in a second.
3. Personality lives in the ghost and the shapes, never in the controls: buttons, inputs and lists stay standard.
4. Nothing the developer does a hundred times a day waits for an animation.
