<img src="docs/icon.png" width="72" alt="PC-Chat icon: a chat bubble on a brown tile">

# PC-Chat

**[Download for Windows and Android](https://jiraiya78.github.io/pc-chat/)**

PC-Chat is a small app for Windows and Android that sends text and files between two devices on the same local network, over a connection that stays open until you disconnect. It can hold several at once, one chat per device.

![PC-Chat demo: two PCs connect and send text and files, a third joins for a group chat, then the dark theme](docs/demo.gif)

[Watch the demo as MP4](docs/demo.mp4) (with a group chat, no sound)

## Features
- Copy and paste text between PCs, including many lines, tabs and indentation
- Drag, paste or pick files and folders to send them, in either direction; received files go to `Downloads\PC-Chat`
- Finds the other PC automatically, and reconnects if the network drops
- Encrypted connection that the receiving PC has to accept; you can always accept a device you trust, or accept everyone (off unless you turn it on)
- Desert brown light theme and a dark theme
- A notification sound you can switch off
- Android app: connect a phone to a PC, and send from other apps with Share

## Screenshots
![Light theme: text and files sent between two PCs](docs/chat-light.png)
![Dark theme: the same conversation](docs/chat-dark.png)
![The receiving PC is asked to accept the connection](docs/connect.png)
![Group chat between three PCs, one of them the host](docs/group.png)

## Requirements and limits
- Two Windows 64-bit PCs on the same local network (developed and used on Windows 11)
- Several chats at once, and one group chat hosted by a PC (it passes messages and files on, so it must stay open)
- The Android app also works on Android TV with the remote
- No automatic updates: the update button asks GitHub only when you press it, then downloads, checks and installs the new version
- A file interrupted by a dropped connection is not resumed; send it again
- The first connection does not verify the other PC's identity, so use it on a network you trust, not public Wi-Fi
- The phone app needs Android 11 or later and the same network as the PC
- No iPhone, Mac or Linux version

## Use
Download `PC-Chat.exe` from the [latest release](https://github.com/jiraiya78/pc-chat/releases/latest) and run it on both PCs, allow it on private networks if Windows Firewall asks, pick the other PC, click **Connect**, and accept on the other side. It is a single file with nothing to install. The file is not code-signed, so Windows SmartScreen may warn: choose **More info**, then **Run anyway**.

## FAQ
**Is it free?** Yes. PC-Chat is free and open source under the GPL-3.0.

**Does it send my data anywhere?** No. It connects the two PCs directly on your network, with no account, server or telemetry.

**Does it work with the LocalSend app?** No. PC-Chat only talks to PC-Chat.

**What else could I use?** [LocalSend](https://github.com/localsend/localsend) sends files and text between many kinds of devices, including phones, one transfer at a time. Mouse Without Borders in Microsoft PowerToys shares one clipboard, mouse and keyboard between Windows PCs.

## Build
Needs the .NET 11 SDK.

```powershell
dotnet publish PCChat.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish
```

The Android app also needs the `android` workload (`dotnet workload install android`) and the Android SDK:

```powershell
dotnet build android/PCChat.Android.csproj -c Release
```

## Licence
Copyright (C) 2026 jiraiya78. Licensed under the [GNU General Public License v3.0](LICENSE). The bundled fonts keep their own SIL Open Font License.

## Credits
- [LocalSend](https://github.com/localsend/localsend) is the project that led to this one. PC-Chat contains no LocalSend code, does not use its protocol, and is not affiliated with it.
- [Inter](https://github.com/rsms/inter) and [JetBrains Mono](https://github.com/JetBrains/JetBrainsMono) are bundled under the SIL Open Font License; see `Fonts/`.
