# PC-Chat

A small Windows app for two PCs on the same network: one connection that stays open until you disconnect, with text and files going both ways.

- Copy and paste text between PCs, including multi-line text and tabs
- Drag, paste or pick files and folders to send them; received files go to `Downloads\PC-Chat`
- Finds the other PC automatically, and reconnects if the network drops
- Encrypted connection, and the receiving PC has to accept it
- Light (desert brown) and dark themes

## Use
Run `PC-Chat.exe` on both PCs, allow it on private networks if Windows Firewall asks, pick the other PC and click **Connect**, then accept on the other side.

The connection does not verify the other PC's identity on first connect. Use it on a network you trust.

## Build
Needs the .NET 11 SDK.

```powershell
dotnet publish PCChat.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish
```

## Fonts
Inter and JetBrains Mono are bundled under the SIL Open Font License; see `Fonts/`.
