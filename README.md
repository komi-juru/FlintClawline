# FlintClawline

A Hollow Knight: Silksong mod that applies Flintslate's fire element effect to Clawline.

## Installation

1. Install [BepInEx](https://github.com/BepInEx/BepInEx) for Silksong.
2. Download `komi-juru-FlintClawline-<version>.zip` from the [latest release](https://github.com/komi-juru/FlintClawline/releases/latest).
3. Extract `FlintClawline.dll` into `Hollow Knight Silksong/BepInEx/plugins/`.
4. Launch the game.

## Building

```sh
dotnet build -c Release
```

The plugin is written to `bin/Release/netstandard2.1/FlintClawline.dll`, and a
release-ready archive is produced at `release/komi-juru-FlintClawline-<version>.zip`.

To have builds install straight into your game folder, create `SilksongPath.props`
(see the comment in `FlintClawline.csproj`, or run `dotnet new silksongpath`).
