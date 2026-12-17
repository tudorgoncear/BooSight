# Contributing to BooSight

Thanks for wanting to make BooSight better.

## Ways to help

- **Report a bug**: open an *issue* with the «Bug» template. The more concrete (what you did, what you expected, what happened, BooSight and Windows versions), the sooner it gets fixed.
- **Suggest an idea**: open an *issue* with the «Idea» template. For big changes, talk about it before coding, so you don't work on something that won't fit.
- **Code**: look for *issues* labelled `good first issue` or `help wanted`, or propose your own.
- **Docs and translations**: they count too, a lot.

## Setting up

You need **Windows 10/11** and the **.NET 10 SDK**.

```
git clone <your fork>
cd BooSight
dotnet run
```

- Test data goes to `%LocalAppData%\BooSight\`. To start from scratch, rename that folder.
- BooSight uses port `5199`. Only one instance can be open.

## Language: English in the code, translations in `es.json`

Everything in the repository is in English: code, identifiers, comments, logs, prompts for the AIs and docs.

- **UI texts are written in English in the code**, and the English text is the key: `Loc.T("Save")`, `Loc.F("{0} files read", n)`, or `{loc:T 'Save'}` in XAML.
- **The Spanish translation** lives in `Assets/i18n/es.json` (English → Spanish). When you add or change a UI text, add its entry there too. A missing entry just shows the English text.
- If the same English word needs two different Spanish translations, add a context suffix to the key: `Loc.T("New@@f")` shows «New» in English and uses the `"New@@f"` entry in `es.json` («Nueva»).

A few things are **deliberately kept in Spanish** because they are saved on users' disks or are part of the API that AIs already use. Don't rename them, or existing data and connected projects will break:

- Data file and folder names in `%LocalAppData%\BooSight\` and in projects (`explicaciones.json`, `glosario.json`, `atencion.json`, `docs/decisiones/`, `boo-espacio.json`, `plantillas/`…).
- Saved values: theme ids (`tradicional`, `oscuro`, `claro`), detail levels (`breve`, `normal`, `completo`), layers and categories (`infraestructura`, `sin-indicar`, `arquitectura`, `codigo`…), crash report fields, and markers saved in the chat history (`Archivos cambiados: `).
- MCP tool parameter names and values (`captura`, `detalle`, `buscar`…) and the server's health answer «BooSight funcionando».
- File template variables (`{{Nombre}}`, `{{nombre}}`, `{{archivo}}`, `{{carpeta}}`, `{{año}}`, `{{fecha}}`, `{{nombre-kebab}}`) and the `[[tarea-hecha:…]]` marker.
- Patterns that recognise Spanish text written by people or tools (error messages, older rules, search stopwords, Spanish palette keywords).
- The release notes exported for the website (`--novedades`), which are translated separately.

## How we work

- **One pull request, one change.** Small and focused ones get reviewed sooner.
- **Explain the why** in the description, the way BooSight asks AIs to: what problem there was, what you decided and what you ruled out.
- **Visible changes**: add a screenshot or a GIF.
- **UI texts**: clear, and buttons named after their action («Save», «Connect project…»). Remember the `es.json` entry.
- **Design**: follow `DESIGN.md` (colours, typefaces, spacing). `PRODUCT.md` explains who BooSight is for and what it isn't.
- **Code**: C# with *nullable* enabled, MVVM with CommunityToolkit.Mvvm, comments that explain the why, not the what.
- **No new dependencies** without discussing it in the *issue* first.
- Check it builds with no new errors (`dotnet build`) and test your change by hand, in English and in Spanish (Settings → Language).

## The contributor agreement (CLA)

On your first pull request, a bot will ask you to accept the [CLA](CLA.md) by writing a comment. It's once and for good. In short:

- Your code **becomes part of BooSight** and belongs to BooSight, not to any one person: the whole code base is a single whole.
- You **stay credited** as its author: your name goes in [CONTRIBUTORS.md](CONTRIBUTORS.md) when your first pull request is merged.
- It will always be available in the **free version** of BooSight (Apache 2.0), and it may also be used in **paid versions** (for example, a future Pro edition). That's how the project can be maintained.

## What gets accepted

The maintainer reviews each pull request and decides whether it goes in. They may ask for changes, or not accept it if it doesn't fit the project's direction (`PRODUCT.md`), even if it's well done. That's why big changes are worth discussing first.

Some features may be reserved for a future Pro edition. If you propose something that clashes with that, we'll say so clearly in the *issue*, before you invest time.

## Code of conduct

Treat everyone with respect: criticise the code, never the people. No insults, harassment or discrimination of any kind. Anyone who doesn't respect these rules may be blocked from the project. If you see something like that, tell the maintainer.

## Security

If you find a vulnerability, **don't open a public issue**: write to the maintainer privately (GitHub → *Security* → *Report a vulnerability*).

---

## Your own version

If you make your own version of BooSight (a fork), read [TRADEMARK.md](TRADEMARK.md): another name, another icon and your own `BooUpdateUrl`.
