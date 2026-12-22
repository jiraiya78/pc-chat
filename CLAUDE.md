# PC-Chat

Small Windows app for two PCs on the same network: a connection that stays open until disconnected, with text and files both ways. WPF, .NET 11, no packages. Current version **1.3.0**.

## Commands
- Build: `dotnet build -c Release`
- Test (two links on loopback, about 30 s): `bin\Release\net11.0-windows\PC-Chat.exe --selftest <report.txt>` (exit code = failures)
- Layout check: `PC-Chat.exe --shot <out.png> [dark] [ask]` renders the window with sample content (`ask` adds the connect card)
- Demo media: `PC-Chat.exe --demo <frames dir>`, then `python tools/render_demo.py <frames dir>` (`--sheet` previews) writes `docs/`. Needs Pillow and PyAV: use `D:\AppDev\ArtAssetMaker\engine\ComfyUI_windows_portable\python_embeded\python.exe`.
- Icon: `python tools/make_icon.py` writes `app.ico` and `docs/icon.png`.
- Publish (bump `<Version>` in PCChat.csproj first):
  `dotnet publish PCChat.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish`
  A "GenerateBundle ... Manifest state" error means publish\PC-Chat.exe is running: close it first.
  Keep `IncludeAllContentForSelfExtract`: without it the single-file exe crashes at start (BadImageFormatException on DirectWriteForwarder.dll, .NET 11.0.0).

## Structure
```
PCChat.csproj   project file and version
Program.cs      entry point, --selftest, --shot
MainWindow.cs   layout and behaviour (code only)
Theme.xaml      control styles (buttons, boxes, switch, scroll bars, menus)
Theme.cs        light (desert brown) and dark colours, title bar, animations
Link.cs         connection: TLS, framing, text, files, reconnect
Fonts/          Inter (interface) and JetBrains Mono (messages, typing), OFL, copied from PDFCraft-MAA
Discovery.cs    finds other PC-Chat windows by UDP broadcast
Demo.cs         scripted two-window recording for the README
LICENSE         GPL-3.0
app.ico         app icon (chat bubble)
tools/          make_icon.py, render_demo.py
docs/           README screenshots, demo.gif, demo.mp4, icon.png
publish/        PC-Chat.exe, the single file to copy to each PC (not in git)
README.md       what the app is and how to build it
```

## Decisions
- Licence: GPL-3.0 (`LICENSE`), chosen by the owner; bundled fonts stay under OFL.
- Own protocol over one TLS TCP socket (port 53400, TCP and UDP). LocalSend's protocol is one request per transfer, so it can't hold an open two-way session; PC-Chat does not talk to the LocalSend app.
- File-name cleaning and adapter filtering come from `D:\AppDev\MinExplorer\LocalSend`.
- Incoming connections need a Yes on the receiving PC. The certificate is made fresh each run and not verified on first connect (so no protection against an active attacker on the LAN); it is pinned for reconnects.
- Theme follows Windows until the user toggles it; the choice is in `%APPDATA%\PC-Chat\theme.txt`. Animations are off when Windows has them off.
- Folders open through the shell, so the default file manager (e.g. MinExplorer) gets them. "Show in folder" selects the file only when that is File Explorer.
- One connection at a time. Received files go to `Downloads\PC-Chat`, never overwriting.

## Progress (2026-12-22)
- 1.0.0: the user confirmed it works great between their PCs.
- 1.1.0: new UI, light/dark themes, transitions, default file manager. Self-test passes; screenshots of both themes checked; the published app toggled the theme and opened the address list without crashing, and discovered the other PC.
- Not tried by hand: how the transitions feel, the drop overlay, right-click menu, "Show in folder" and the received-files button with MinExplorer.
- 1.2.0: bundled Inter and JetBrains Mono, larger text and window.
- 1.2.1: fixed paste keeping only the first line (the box needs AcceptsReturn; AcceptsTab keeps tabs). Checked with a temporary in-app paste test.
- 1.2.2: the received-files button started another PC-Chat when PC-Chat.exe sat in Downloads; folders are now opened with a trailing backslash.
- 2026-12-22: public repo github.com/jiraiya78/pc-chat, exe attached to releases. Commits use the GitHub no-reply address (set in the repo config).
- 1.3.0: app icon, README screenshots and demo, LocalSend credit (no LocalSend code is used; name cleaning is from the owner's MinExplorer).
- A file cut off by a dropped connection is not resumed; send it again.

## Todo
- [ ] User to try 1.3.0 on both PCs
- [x] Professional UI, dark mode, desert brown light mode, transitions, default explorer
- [x] Connection, text, files and folders both ways, auto-reconnect, discovery, single-file publish
