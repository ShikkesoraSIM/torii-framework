# torii-framework

Cross-platform .NET game and UI framework fork maintained for [Torii](https://toriinova.com).

## Overview

`torii-framework` provides the rendering pipeline, input handling, audio plumbing, layout engine, and visual test harness used by the Torii desktop client.

## Requirements

- A desktop platform with the [.NET 10 SDK](https://dotnet.microsoft.com/download) (or .NET 11 SDK for Nova builds).
- On Linux, a system-wide `ffmpeg` installation is required for video decoding.

## Building & Testing

Open one of the platform-specific `.slnf` solution filter files in Rider or Visual Studio, or build from the command line:

```bash
dotnet build osu.Framework/osu.Framework.csproj
```

Code analysis can be run with `./InspectCode.ps1` (Windows) or `./InspectCode.sh` (Linux/macOS).

## License & Attribution

This repository is licensed under the **MIT License** (see `LICENCE` and `THIRD-PARTY-NOTICES.txt`). All upstream copyright notices and third-party attributions are preserved in full.

> Torii is an independent community project and is not affiliated with, endorsed by, or sponsored by ppy Pty Ltd or any third-party rhythm game.
