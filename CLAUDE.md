# PC-Chat

Small Windows app for two PCs on the same network: a connection that stays open until disconnected, with text and files both ways. WPF, .NET 11, no packages. Also an Android app in `android/`. Current version **1.8.1**.

## Commands
- Build: `dotnet build -c Release`
- Test (three links on loopback, about 30 s): `bin\Release\net11.0-windows\PC-Chat.exe --selftest <report.txt>` (exit code = failures)
- Android APK: `dotnet build android/PCChat.Android.csproj -c Release` writes `android/bin/Release/net11.0-android/io.github.jiraiya78.pcchat-Signed.apk` (debug key). Install: `adb install -r <apk>`. On each release raise ApplicationVersion and ApplicationDisplayVersion too.
- Website: `docs/index.html`, served by GitHub Pages from main `/docs` at https://jiraiya78.github.io/pc-chat/. Its buttons fetch `PC-Chat.exe` and `PC-Chat.apk` from the latest release, so every release needs both under those names. Update the version there and in `docs/llms.txt`, and the date in `docs/sitemap.xml`.
- Release APK: add `-p:AndroidKeyStore=true -p:AndroidSigningKeyStore=<key> -p:AndroidSigningKeyAlias=pcchat -p:AndroidSigningStorePass=file:<pass> -p:AndroidSigningKeyPass=file:<pass>` to `dotnet publish android/PCChat.Android.csproj -c Release`. Key and password are in `%USERPROFILE%\.pc-chat-signing` (never commit; losing them means users must reinstall).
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
Link.cs         connections: one Chat per device; TLS, framing, text, files, reconnect
Fonts/          Inter (interface) and JetBrains Mono (messages, typing), OFL, copied from PDFCraft-MAA
Discovery.cs    finds other PC-Chat windows by UDP broadcast
Trust.cs        trusted devices, auto-accept all, and this device's identity key (both apps)
Links.cs        finds web addresses in messages (both apps; http and https only)
Updates.cs      latest GitHub release: version check, checked download (update button, both apps)
Demo.cs         scripted two-window recording for the README
LICENSE         GPL-3.0
app.ico         app icon (chat bubble)
android/        phone app: MainActivity.cs (screen), Hub.cs (connection state), HubService.cs (background, notifications); builds Link.cs, Discovery.cs, Updates.cs, Links.cs and Trust.cs from the root; Installer.cs installs a downloaded APK; Resources/drawable/ic_*.xml are the button icons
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
- Trust (1.8.0): each install keeps a P-256 key (`identity.key`); the Hello carries the public key and a signature over the receiver's certificate hash and the token, so a name, address or replayed Hello is not enough. Older peers send no key: they can't be trusted, only accepted each time (or by auto-accept all). Kept in `%APPDATA%\PC-Chat` (PC) and the app's files folder (phone): `trusted.json`, `accept-all.txt`.
- Theme follows Windows until the user toggles it; the choice is in `%APPDATA%\PC-Chat\theme.txt`. Animations are off when Windows has them off.
- Folders open through the shell, so the default file manager (e.g. MinExplorer) gets them. "Show in folder" selects the file only when that is File Explorer.
- Several chats at once, one per device; 1.4.x peers still work (they refuse a second connection).
- Group chat (1.6.0): one group per host PC, star-shaped. Members send to the host, which relays; files are saved on the host first. Added frame kinds (Features, Group, GroupText, GroupLeave) and Offer.Group/From; older peers ignore them and can't be added. Only the PC can host; Android can join.
- A chat stays listed after disconnecting until removed (X); history is in memory only. A device that comes back is matched by token, then by name, so two devices with the same name can share a disconnected chat.
- Received files go to `Downloads\PC-Chat`, never overwriting.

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

## Progress (2026-12-23)
- 1.4.0: Android app (.NET for Android, chosen by the user over Kotlin so the protocol code is shared). No NuGet or AndroidX packages; min Android 11. Installed the .NET `android` workload; Android Studio's JDK 25 works.
- Shared code changed: `FileItem.Open` and `Link.SendItems` (phone files have no path), no ExclusiveAddressUse off Windows, OS path separator for received files. PC build and self-test pass.
- Tested on a real Android 16 phone against a test peer built from Link.cs: discovery, phone-to-PC connect, text and files both ways (30 MB hash matched), text arriving with the screen locked, foreground service ending on disconnect.
- Fixed: PC could not reach the phone because the PC's VPN (TAP adapter) routes the home subnet too. Link now connects from the adapter on the target's subnet (Discovery.SourceFor). VPN and mobile-data adapters are not listed or announced on.
- Fixed: the phone receives no broadcasts on this network (unicast arrives), so each side also sends its announcement straight to peers it has heard. A PC must run 1.4.0 to show up in the phone's Find.
- Both apps always show their own address. The phone keeps a foreground service while waiting, so a PC can connect with the app in the background; the request shows a notification with Accept and Decline.
- 1.4.1: version shown beside the title on both apps; a "New chat with X" line when connecting to a different device or after a disconnect; phone Find keeps searching for 10 s; discovery entries last 15 s. New PC build: publish\PC-Chat.exe.
- 1.4.2: notification sound with a Sound switch on both apps (PC: %APPDATA%\PC-Chat\mute.txt means off; phone: a second, silent notification channel). The phone keeps the cursor in the typing box. User confirmed 1.4.1 works well; sound not yet heard. PC build is in publish-new\ (publish\ was in use).
- The PC drop-down does not refresh while connected. A phone with its screen off may stop announcing and drop out of lists; manual IP still works.
- adb cannot inject taps on this phone, so UI taps need the user.
- The PC can start the connection to the phone only while the phone app or its notification is there (Quit on the notification stops it).

- 2026-12-23: released v1.4.2 (PC-Chat.exe and PC-Chat.apk) and the website. password.txt holds the password on two lines because apksigner reads one per password. If `dotnet publish` signing fails, sign the unsigned APK with build-tools `apksigner` and check with `apksigner verify`.

## Progress (2026-12-29)
- 1.5.0: several chats at the same time. PC: chat list in a left side bar with unread counts, per-chat history and draft. Phone: chat chips under the header (no side bar on a narrow screen), Disconnect all on the notification, "Send to" picker when sharing with several connected.
- Fixed in passing: Disconnect from the connecting side closed the socket before sending the goodbye.
- Verified: self-test (24 checks) passes, both builds have no errors, PC screenshots in both themes, `--demo` run. Not tried: between real devices, and the Android app at all (no phone connected).
- Update button on both apps (sidebar on PC, header on phone): compares with the latest GitHub release tag (`vX.Y.Z`) and opens the download in the browser; no self-replacing. Release assets must keep the names PC-Chat.exe and PC-Chat.apk. The GitHub request was checked (returns 1.4.2); the buttons have not been pressed.
- PC build is in publish\ (publish-new\ was in use). 

- 1.6.0 (2026-12-29, released): group chat (PC "New group" button; host shows "Members"), Android TV remote support (focus rings, chips updated in place, one-line box with Send key on TV, leanback launcher and banner). Self-test (33 checks, includes the group) passes; both builds clean; APK manifest has the leanback launcher. Not tried: any Android or TV screen (no device or TV emulator image here), a group between real devices.
- PC exe and release-signed APK are in publish\.

- 1.7.0 (2026-12-29, released): one-click update. PC downloads beside the exe, checks size and SHA-256 from GitHub's asset digest, renames the running exe to .old, restarts with `--updated <pid>`. Android uses PackageInstaller (REQUEST_INSTALL_PACKAGES; system confirm; notification to reopen). Release assets must keep their names and have a digest. PC path tested for real (a 1.5.9 build updated itself to released 1.6.0); Android path never run. Demo now has a three-PC group scene (pushed, 4c9a2c3).

- 1.7.1 (2026-12-29, released): phone cursor left the typing box after Send or an incoming message, because ScrollView.FullScroll moves focus; now SmoothScrollTo. Not checked on a device.
- 1.7.1 also: web links in messages are clickable on both apps (PC uses a RichTextBox only for messages with a link). No link has been clicked.

## Progress (2026-12-30)
- 1.8.0 (released 2026-12-30): "Always accept from this device" on the connect request (both apps, and the phone's notification), an "Auto-accept all" switch (PC side bar, phone footer) and a "Trusted devices" list to forget them. Self-test passes (41 checks); PC screenshots checked in both themes. Not tried: anything on a phone, or between real devices. PC exe and release-signed APK are in publish\.

- 1.8.1 (released 2026-12-30): phone UI decluttered. Downloads, Settings, Find, Connect, Disconnect/Reconnect and Send are icon buttons; auto-accept all, trusted devices, auto-copy, sound and update check moved to a full-screen Settings page. Builds clean; no screen seen (no device or emulator image). Only the Android app changed.

## Todo
- [ ] Check the 1.8.1 phone layout and Settings page on a phone (and TV)
- [ ] Try 1.8.0 on real devices: always accept (after restarting both), forget, auto-accept all, and the phone's notification button
- [x] 2026-12-30: released v1.8.0, website updated
- [ ] Check the phone cursor stays in the box; releasing 1.7.1 also tests one-click update from 1.7.0
- [ ] Try the one-click update on a phone
- [x] 2026-12-29: released v1.7.0; one-click update can first be seen on the release after it
- [ ] Try the group on real devices, and the TV remote on an Android TV
- [x] 2026-12-29: released v1.6.0 (demo media still from 1.5.0; the only visible change is the group button)
- [ ] Try the update button from 1.5.0 to 1.6.0 (PC and phone)
- Pushing: plain `git push` uses another account (turtlerockcreative) and gets 403; use `git -c credential.helper= -c "credential.helper=!gh auth git-credential" push`
- [ ] Try 1.5.0 on real devices: two or more chats at once; on the phone the chips, share picker and notifications
- [x] 2026-12-29: released v1.5.0 (PC-Chat.exe, PC-Chat.apk), website and demo media updated; demo renders at scale 1.1 so two wider windows fit 1920
- [ ] Test by hand: Share from another app, tap to open a received file, light theme, reconnect after Wi-Fi drops, against the real PC app
- [ ] User to put 1.4.0 on both PCs; test Accept from the notification, and connecting with the phone screen locked
- [ ] User to back up %USERPROFILE%\.pc-chat-signing; uninstall the debug build on the phone before installing the release APK
- [ ] Add the site to Google Search Console and Bing Webmaster Tools (user's sign-in)
- [ ] User to try 1.3.0 on both PCs
- [x] Professional UI, dark mode, desert brown light mode, transitions, default explorer
- [x] Connection, text, files and folders both ways, auto-reconnect, discovery, single-file publish
