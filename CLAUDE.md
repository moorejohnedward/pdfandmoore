# Working on PDF and Moore

PDF and Moore is John's all-in-one PDF, Word, spreadsheet, slide and email app (C#, WPF, .NET 8, WebView2; the editor is the web app in `PdfAndMoore/wwwroot`). It opens files from other people, reads email and holds Claude keys and email passwords, so treat it like a browser. This repo is **public**: anything committed here can be read by anyone.

Security rules for every change (Claude reads these first; same rules as kht-checkin, 11/29/2026):
- Never put a key, token, password, phone number or personal email in code, tests, logs, commits or chat. Personal details (signatures, accounts) live only in the per-profile settings on the PC. A key that was ever pasted into a chat counts as leaked: revoke it and make a new one. Every push is scanned (`.github/workflows/secret-scan.yml`).
- Every file, email, web page and AI reply is untrusted. Put text on screen with `textContent` or `escapeHtml()`, never raw into `innerHTML`. Parse outside HTML with `DOMParser` (inert). Email HTML only goes in the sandboxed mail iframe (no `allow-scripts`, no `allow-same-origin`).
- The host bridge (`Services/HostBridge.cs`) can read and write files, send email and sign. Only pages on `https://app.pdfandmoore/` may use it: keep the `IsAppPage` checks on `WebMessageReceived` and `NavigationStarting` in every window that has a bridge. A new bridge command checks its arguments in C# (paths, sizes, types) and never runs a shell command built from text.
- Keys and passwords are stored only with Windows DPAPI under the user's profile, used only by the C# side, never sent to the web page in full.
- The updater installs a release only when its `PdfAndMoore.exe.sha256` is present and matches. Never make that check optional.
- New libraries (NuGet or files in `wwwroot/lib`): check the project first (real project, known owner, recent release: AI tools invent package names), pin the version, note it in `DEVLOG.md`.
- `.claude/settings.json` blocks reading key files, force pushes, `--no-verify` and `sudo`. Don't work around a blocked action; ask John.

Working rules:
- Every version gets a `CHANGELOG.md` entry (newest first) and a `DEVLOG.md` entry (oldest first, new entries at the end). The Release workflow publishes when `<Version>` in `PdfAndMoore/PdfAndMoore.csproj` goes up.
- The project lives on SHOP-DESK at `C:\Moore\School\PDF and Moore`.
