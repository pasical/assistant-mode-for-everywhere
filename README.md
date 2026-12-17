# Assistant Mode

[Download 1.0.14](https://github.com/pasical/assistant-mode-for-everywhere/releases/tag/v1.0.14) · [中文说明](mods/Everywhere.Mods.AssistantMode/README.zh-Hans.md) · [User guide](mods/Everywhere.Mods.AssistantMode/README.md)

Assistant Mode is an independent community mod for [Everywhere](https://github.com/Sylinko/Everywhere). Pick a window, circle part of the screen, or ask about selected text. Read the reply in a compact panel and continue the same conversation in the full chat window.

## Install

1. Download `pasical.assistant-mode-1.0.14.zip` from the release. Import the ZIP from Everywhere's Mods page. Enable the mod and restart Everywhere if prompted.
2. Assign a shortcut in the mod settings. You can also open `sylinko-everywhere://assistant`.
3. For text actions, enable **Take over text selection**, select text in another app, and press the shortcut.

**Screen context** is on by default for ordinary questions when screen capture is available. Check the eye button before sending. The selection toolbar starts with screen context off. On macOS, direct text selection uses Accessibility and screen capture uses Screen Recording access.

## Source and build

The release was built locally with .NET SDK 11.0.101 and tested on Apple Silicon with an Everywhere canary build. Other platforms have not been verified for this release. Some [host integrations](mods/Everywhere.Mods.AssistantMode/HostIntegration.md) depend on the installed version of Everywhere.

The projects use the SDK and build targets from [this Everywhere revision](https://github.com/Sylinko/Everywhere/tree/f8f3a0c316db72daf1341053811670fd094fa9ff). Run these commands from the root of this repository on a Mac with the Everywhere app installed and the upstream build prerequisites available.

```sh
git clone https://github.com/Sylinko/Everywhere.git host
git -C host checkout --detach f8f3a0c316db72daf1341053811670fd094fa9ff
git -C host submodule update --init --recursive
cp -R mods/Everywhere.Mods.AssistantMode mods/Everywhere.Mods.AssistantMode.Tests host/mods/
cd host
dotnet build mods/Everywhere.Mods.AssistantMode -c Release -t:EverywherePack \
  -p:MinVerSkip=true -p:EverywhereHost=/Applications/Everywhere.app/Contents/MonoBundle
dotnet test mods/Everywhere.Mods.AssistantMode.Tests -c Release
```

The archive is written under `mods/Everywhere.Mods.AssistantMode/bin/Release/net11.0/`. The test project uses the source checkout of the host.

## License

[AGPL-3.0-only](LICENSE). The mod uses the installed host's controls. The host application, its branding, and Evy artwork are not bundled with this project.
