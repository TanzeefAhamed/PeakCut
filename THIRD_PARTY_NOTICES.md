# Third-Party Notices

PeakCut uses the following open-source libraries, fonts, and tools. Exact versions are pinned in the project `.csproj` files.

## NuGet Packages (.NET)

| Package | Pinned Version | License | Source |
|---|---|---|---|
| `WPF-UI` | `4.3.0` | MIT | https://github.com/lepoco/wpfui |
| `CommunityToolkit.Mvvm` | `8.4.2` | MIT | https://github.com/CommunityToolkit/dotnet |
| `System.Security.Cryptography.ProtectedData` | `11.0.1` | MIT | https://github.com/dotnet/runtime |
| `Whisper.net` (+ Runtime / Cuda / Vulkan) | `1.9.6` | MIT | https://github.com/sandrohanea/whisper.net |
| `OpenCvSharp4` (+ runtime.win) | `4.14.0.20261127` | Apache-2.0 | https://github.com/shimat/opencvsharp |
| `xunit` | `2.9.3` | Apache-2.0 | https://github.com/xunit/xunit |
| `xunit.runner.visualstudio` | `3.1.4` | Apache-2.0 | https://github.com/xunit/visualstudio.xunit |
| `Microsoft.NET.Test.Sdk` | `17.14.1` | MIT | https://github.com/microsoft/vstest |
| `coverlet.collector` | `6.0.4` | MIT | https://github.com/coverlet-coverage/coverlet |

## Bundled Fonts

Full license texts are bundled alongside the font files in `assets/fonts/`.

| Font Family | License | Files |
|---|---|---|
| **Sora** | SIL Open Font License 1.1 | `assets/fonts/Sora-500.ttf`, `Sora-600.ttf`, `Sora-700.ttf` (`Sora-OFL.txt`) |
| **Inter** | SIL Open Font License 1.1 | `assets/fonts/Inter-400.ttf`, `Inter-500.ttf`, `Inter-600.ttf`, `Inter-700.ttf` (`Inter-OFL.txt`) |

## External Runtime Tools (Not Bundled in Source)

| Tool / Model | License | How PeakCut Uses It |
|---|---|---|
| **FFmpeg** (`winget install Gyan.FFmpeg`) | GPL v3 / LGPL v2.1 (depending on user-installed build) | Invoked as a separate external CLI process for audio extraction, probing, and rendering. PeakCut does not statically link FFmpeg. |
| **yt-dlp** | The Unlicense (Public Domain) | Downloaded on demand to `%LOCALAPPDATA%\PeakCut\tools\yt-dlp.exe` and invoked as a separate external process. |
| **OpenCV Haar Cascade** (`haarcascade_frontalface_default.xml`) | Apache-2.0 | Downloaded on demand to `%LOCALAPPDATA%\PeakCut\models\` from `opencv/opencv`. |
| **Whisper GGML Models** (`whisper.cpp` / OpenAI Whisper) | MIT | Downloaded on demand to `%LOCALAPPDATA%\PeakCut\models\` via `Whisper.net`. |
