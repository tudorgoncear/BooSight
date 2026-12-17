# Third-party notices

BooSight is licensed under the Apache License 2.0 (`LICENSE`, with `NOTICE`). It includes the open source components
below, all under permissive licenses compatible with Apache 2.0. Their copyright notices and license texts follow, as
those licenses require. The files referenced here are in the `Licenses` folder, next to this one.

## Components included in BooSight

| Component | Version | License | Copyright | Source |
|---|---|---|---|---|
| AvalonEdit | 6.3.1.120 | MIT | Copyright (c) 2000-2025 AlphaSierraPapa for the SharpDevelop Team | https://github.com/icsharpcode/AvalonEdit |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | Copyright (c) .NET Foundation and Contributors | https://github.com/CommunityToolkit/dotnet |
| DiffPlex | 1.9.0 | Apache-2.0 | Copyright (c) Matthew Manela | https://github.com/mmanela/diffplex |
| EasyWindowsTerminalControl | 1.0.38 | MIT | Copyright (c) MitchCapper 2026 | https://github.com/MitchCapper/EasyWindowsTerminalControl |
| Microsoft.Terminal.Wpf (CI.Microsoft.Terminal.Wpf package) | 1.25.260303002 | MIT | Copyright (c) Microsoft Corporation | https://github.com/microsoft/terminal |
| Microsoft.Windows.Console.ConPTY | 1.24.260710001 | MIT | Copyright (c) Microsoft Corporation | https://github.com/microsoft/terminal |
| Markdig | 1.6.0 | BSD-2-Clause | Copyright (c) Alexandre Mutel | https://github.com/xoofx/markdig |
| Microsoft.Extensions.AI.Abstractions | 10.11.0 | MIT | Copyright (c) .NET Foundation and Contributors | https://github.com/dotnet/extensions |
| Microsoft.Web.WebView2 | 1.0.4314.35 | BSD-3-Clause | Copyright (C) Microsoft Corporation | https://aka.ms/webview |
| ModelContextProtocol, .Core, .AspNetCore | 2.4.0 | Apache-2.0 | Copyright (c) Model Context Protocol a Series of LF Projects, LLC | https://github.com/modelcontextprotocol/csharp-sdk |
| System.Management | 10.0.0 | MIT | Copyright (c) .NET Foundation and Contributors | https://github.com/dotnet/runtime |
| System.CodeDom | 7.0.0 | MIT | Copyright (c) .NET Foundation and Contributors | https://github.com/dotnet/runtime |
| Velopack | 1.2.161 | MIT | Copyright (c) Velopack Ltd. | https://github.com/velopack/velopack |
| .NET runtime (inside the installer) | 10.0 | MIT | Copyright (c) .NET Foundation and Contributors | https://github.com/dotnet/runtime |
| Fredoka, Nunito (fonts) | | SIL OFL 1.1 | See `Assets/Fonts/OFL-*.txt` | https://fonts.google.com |
| Lucide (some interface icons) | | ISC | Copyright (c) Lucide Contributors 2022; portions Copyright (c) Cole Bemis 2013-2022 (Feather, MIT) | https://lucide.dev |

Notices of the components these include in turn:

- .NET runtime and System.* packages: `Licenses/dotnet-THIRD-PARTY-NOTICES.txt`
- CommunityToolkit.Mvvm: `Licenses/CommunityToolkit-THIRD-PARTY-NOTICES.txt`
- Microsoft.Web.WebView2: `Licenses/WebView2-LICENSE.txt` and `Licenses/WebView2-NOTICE.txt`

The official version of BooSight also includes `extensions/BooSight.Pro.dll`, which is not open source: its terms are
in `extensions/BooSight.Pro.LICENSE.txt`.

## Downloaded on demand (not included in BooSight)

These are downloaded only when you use the feature that needs them, from their official sources, under their own licenses:
Mermaid (MIT) for the architecture diagram, the language servers for autocompletion (for example Eclipse JDT LS, EPL-2.0),
debuggers, compilers and SDKs installed with winget, and the AI agents (Claude Code, Codex, Ollama…).

---

## MIT License

Applies to the components marked MIT above, each with its own copyright line from the table.

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

## Apache License 2.0

Applies to DiffPlex and the ModelContextProtocol packages. The full text is in `LICENSE`, the same license as BooSight.

## BSD 2-Clause License (Markdig)

Copyright (c) Alexandre Mutel. All rights reserved.

Redistribution and use in source and binary forms, with or without modification, are permitted provided that the
following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following
   disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following
   disclaimer in the documentation and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES,
INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY,
WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

## BSD 3-Clause License (Microsoft.Web.WebView2)

Copyright (C) Microsoft Corporation. All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * The name of Microsoft Corporation, or the names of its contributors 
may not be used to endorse or promote products derived from this
software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

## ISC License (Lucide)

Copyright (c) for portions of Lucide are held by Cole Bemis 2013-2022 as part of Feather (MIT). All other copyright (c)
for Lucide are held by Lucide Contributors 2022.

Permission to use, copy, modify, and/or distribute this software for any purpose with or without fee is hereby granted,
provided that the above copyright notice and this permission notice appear in all copies.

THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL WARRANTIES WITH REGARD TO THIS SOFTWARE INCLUDING ALL
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS. IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR ANY SPECIAL, DIRECT,
INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN
ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF
THIS SOFTWARE.
