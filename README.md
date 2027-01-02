# BossNotifier for SPT 5.0

For SPT 4.1.x use version 1.2.1.

A client mod that notifies you which bosses are present in your raid.

## Features

- 🔔 Notification at raid start showing which bosses might be in the raid and which have already spawned
- 📍 Shows boss spawn locations (if Intel Center unlocked), including custom boss groups from `custom_bosses.json`
- ✓ Real-time detection when you get near a boss
- 🌙 Cultist notifications only appear at night (7 PM - 7 AM)
- ⌨️ Press 'O' to show boss notifications again (can change by F12 menu)
  - Press F12 in-game to access BepInEx configuration:
    - Keyboard shortcut (default: O)
    - Show notifications on raid start
    - Intel Center level requirements 

## Installation


1. Download the latest release from [Releases](https://github.com/Mattexe21/BossNotifier/releases/tag/Latest)
2. Extract the zip into your SPT root folder (where `SPT.Server.exe` is)
3. Start the game


## Build Requirements

You need the .NET 10 SDK. Dependencies are restored from NuGet (see `nuget.config`), no game install required:

```
dotnet build -c Release
```

## Credits

- Original mod by [Mattdokn](https://github.com/m-barneto/BossNotifier)
- Custom boss group locations and marker fixes based on [PR #6](https://github.com/Mattexe21/BossNotifier/pull/6) by fernandolirola

## License

MIT License
