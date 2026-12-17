<p align="center">
  <img src="Assets/boo.svg" width="96" alt="">
</p>

<h1 align="center">BooSight</h1>

<p align="center"><strong>Why your AI does things.</strong><br>
The AIs that code in your projects explain every decision to you while they work: what they decided, why, what they ruled out and the code that does it.</p>

<p align="center">
  <a href="https://boosight.com/actualizaciones/BooSight-Setup.exe"><strong>Download for Windows</strong></a> ·
  <a href="CONTRIBUTING.md">Contribute</a> ·
  <a href="LICENSE">Apache 2.0 license</a>
</p>

---

## What it is

When an AI (Claude Code, Codex, Cursor…) codes for you, the diff shows **what** changed, but not **why**. BooSight is a Windows editor that collects, live, the explanation of every important decision your AI makes:

- **The decision** and **the why**, with the context and the alternatives that were ruled out.
- **Which layer it touches** (frontend, backend, fullstack, infrastructure) and what kind it is (architecture, data, security, performance…).
- **The files** and **the code** that implement it.
- **Questions**: if something isn't clear, ask. The AI answers the next time it checks BooSight.

As an editor it has a file tree, a tabbed editor with Markdown preview, a terminal, a built-in browser and a chat with Claude Code, Codex, Ollama or any OpenAI-compatible API. Every change the AI makes shows up with its diff and can be undone.

## Download

**[BooSight-Setup.exe](https://boosight.com/actualizaciones/BooSight-Setup.exe)** · Windows 11 or Windows 10 22H2 · 64-bit (x64) · Free

- Needs about 400 MB of free space. .NET comes included: there's nothing else to install.
- Installs for your user only, **without administrator rights**.
- **Updates itself** when a new version comes out.
- If Windows warns you when opening the installer («Windows protected your PC»), click **More info → Run anyway**. It shows up because the installer isn't digitally signed yet.

Only some features need more: Claude Code or Codex signed in with your account, Ollama for models on your PC (it needs plenty of memory or a good graphics card), Git for the git map and WSL if you pick that terminal. ARM PCs aren't tested yet.

## How it works

1. BooSight has an embedded **MCP server** (`http://localhost:5199/mcp`) and an equivalent HTTP API.
2. **Connect project…**: you pick the folder and BooSight writes `CLAUDE.md`, `AGENTS.md` and `.mcp.json` there, so the AI knows it has to explain itself.
3. You open your AI in that folder and work as usual. Every time it decides something relevant, it calls `explain_decision` and the explanation shows up in BooSight.
4. In **Setup and rules** you decide what the AI has to explain, how, and in how much detail (more detail = more tokens). AIs read those rules with `get_rules`.

For Codex or Cursor, the configuration snippets are in **Setup → Connect the AI**. For any other AI, **Setup → Generate file for the AI…** (or `BooSight.exe --export CONECTAR-BOOSIGHT.html`) creates a self-contained guide you can hand to it.

### If you're an AI and you've been asked to read this

Connect to BooSight and explain your decisions while you work:

1. Read the current instructions: `curl -s http://localhost:5199/api/guide`. If it doesn't answer, ask the developer to open BooSight.
2. Follow them. If you don't see the `explain_decision` MCP tool (normal if the session had already started), **don't wait**: use the HTTP API right away (`POST http://localhost:5199/api/explanations`).
3. Save the guide's rules block in `CLAUDE.md` or `AGENTS.md` and register the server in `.mcp.json`, so the connection carries over to the next session.

## Build from source

You need Windows 10/11 and the **.NET 10 SDK**.

```
git clone https://github.com/tudorgoncear/BooSight.git
cd BooSight
dotnet run
```

Or open `BooSight.csproj` in Visual Studio and press F5. More details in [CONTRIBUTING.md](CONTRIBUTING.md).

## Layout

| Folder | What's in it |
|---|---|
| `Server/` | Embedded server (Kestrel): MCP tools and HTTP API |
| `Ai/` | Connection to each AI (Claude Code, Codex, Ollama, APIs) and permissions |
| `Services/` | Storage, settings, updates, texts for the AI and project connection |
| `Models/` | Explanations, questions, layers and categories |
| `ViewModels/`, `Views/`, `Controls/` | UI (WPF, MVVM with CommunityToolkit.Mvvm) |
| `Workspace/` | Workspace: editor, chat, terminal, browser, diffs |
| `Themes/` | Traditional, Dark and Light themes |
| `Assets/i18n/es.json` | Spanish translation of the UI |

`PRODUCT.md` explains what BooSight is and who it's for; `DESIGN.md`, its design system.

## Your data

Everything is stored on your machine, in `%LocalAppData%\BooSight\`: the explanations (`explicaciones.json`) and the settings (`settings.json`). API keys are stored encrypted with your Windows account. Uninstalling BooSight doesn't delete that folder.

BooSight used to be called **Boo**. The first time it opens, it copies `%LocalAppData%\Boo\` to its own folder and renames the `boo` MCP server to `boosight` in projects that were already connected. The old folder stays as it was: you can delete it whenever you like.

## Contributing

Read [CONTRIBUTING.md](CONTRIBUTING.md). On your first *pull request* you'll be asked to accept the [contributor agreement](CLA.md): your code becomes part of BooSight, your name goes in [CONTRIBUTORS.md](CONTRIBUTORS.md), and it will always be in the free version.

## Open source and the official version

Everything in this repository is BooSight, complete: the editor, the chat with the AIs, the explanations, the MCP
server, the browser, the tools. Built from here, it has no account, no paid plans and sends nothing to boosight.com.

The official version, downloaded from [boosight.com](https://boosight.com), is this same code plus one proprietary
component, `BooSight.Pro.dll`, that loads as an extension (see [`Extensibility/Contracts.cs`](Extensibility/Contracts.cs)).
That component is not open source and is not covered by the Apache 2.0 license. It adds the following; the usage count and crash reports are only sent if you agree when BooSight asks (Settings › About to change it):

- The boosight.com account and the licenses for paid plans (Pro, Team…, coming soon).
- A daily usage count: a random computer ID, the BooSight and Windows versions, the language and your AI provider.
- Crash reports, with folder paths, your Windows user name, the computer name and emails removed.
- Sending the problems and ideas you report from BooSight.

None of it includes your code or your explanations. The full details are in the terms the installer shows, and the
component's own terms are in `BooSight.Pro.LICENSE.txt`, next to it in the installation's `extensions` folder.

## License

BooSight is free software under the **Apache 2.0** license ([LICENSE](LICENSE) and [NOTICE](NOTICE)). You can use it, also at your company, study it, modify it and redistribute it, even inside your own or closed-source products: just keep the copyright notice and the license. It also includes a patent license from contributors.

The name «BooSight» and the ghost logo are the project's trademark and aren't covered by the license: if you publish your own version, give it another name. See [TRADEMARK.md](TRADEMARK.md).

Claude, Codex, Cursor, Gemini, Ollama and the other product names mentioned here are trademarks of their owners. BooSight is not affiliated with or endorsed by them.

© 2026 Tudor Goncear
