<p align="center">
  <img src="assets/branding/peakcut_wordmark.svg" alt="PeakCut — AI Viral Shorts Studio" width="640" />
</p>

<p align="center">
  <strong>Turn long gaming streams, podcasts, and raw videos into viral 9:16 shorts — locally in C# (.NET 10) for $0 extra cost.</strong>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet" alt=".NET 10" />
  <img src="https://img.shields.io/badge/Whisper.net-Local%20CUDA%2FVulkan-2F6BFF?style=flat-square" alt="Whisper.net" />
  <img src="https://img.shields.io/badge/AI-Gemini%20Pro%20CLI%20%2F%20API-7B5CFF?style=flat-square" alt="Gemini" />
  <img src="https://img.shields.io/badge/UI-WPF%20Desktop%20%2B%20CLI-0B0D12?style=flat-square" alt="WPF + CLI" />
  <img src="https://img.shields.io/badge/License-MIT-22C55E?style=flat-square" alt="MIT License" />
</p>

---

## What PeakCut Does

PeakCut is a native Windows desktop studio and CLI built in **C# / .NET 10** that automates the full short-form clipping workflow:

1. **Audio-First Fetch (`yt-dlp` + `FFmpeg`)** — Drop a local video or paste a YouTube/Twitch link. For links, PeakCut downloads **audio only** first and later downloads only the chosen video sections.
2. **Private Local Transcription (`Whisper.net`)** — Runs `whisper.cpp` directly on your GPU (CUDA → Vulkan → CPU fallback) with word-level timestamps. Audio never leaves your machine.
3. **Hype Heat Analysis (`HeatAnalyzer`)** — Scores every second by normalized **audio loudness (RMS)** + **talking speed (words/sec)** and detects peak energy spikes (`1.45x+`).
4. **Bring Your Own AI — Multi-Provider Viral Brain (`AiProviderClient`)** — Plug in **any** AI provider and model you want:
   - **Google Gemini** (`gemini-3.8-flash`, `gemini-2.5-pro`, etc. — free tier at AI Studio)
   - **OpenAI** (`gpt-4.1-mini`, `gpt-4o`, `o4-mini`)
   - **Anthropic Claude** (`claude-sonnet-4`, `claude-3-5-haiku`)
   - **OpenRouter** (200+ models including DeepSeek, Claude, GPT, Llama with one key)
   - **Groq** (sub-second Llama 3.3 / Qwen on free tier)
   - **Ollama** (100% local LLM at `localhost:11434`, \$0)
   - **Custom OpenAI-Compatible** (DeepSeek, xAI Grok, LM Studio, vLLM) or **Offline Local Heat**
   - Built-in **Live Model Discovery (`GET /models`)** fetches every model your API key unlocks, plus platform-tailored viral prompts (**TikTok**, **YouTube Shorts**, **Instagram Reels**), niche modes (**Gaming**, **Podcast**, **Educational**, **Comedy**), and custom creator instructions.
5. **Smart Facecam & 9:16 Reframing (`OpenCvSharp4`)** — Samples frames and detects faces automatically:
   - **Streamer Split**: facecam cropped on top (`1080×768`), gameplay centered underneath (`1080×1152`).
   - **Talking Head**: face-centered `9:16` vertical crop.
   - **Fit**: native portrait or blurred-background vertical letterbox.
6. **4 Viral Caption Themes & GPU Render (`FFmpeg` + `NVENC`)** — Generates ASS karaoke captions (1–3 words at a time) in **Viral Yellow**, **Peak Blue**, **Hormozi Green**, or **Clean Minimal** + optional top Hook Banner, encoded at `1080×1920` via NVIDIA NVENC with automatic `libx264` fallback.
7. **Locked-Until-Watched Review Studio** — Preview clips in the built-in 9:16 player (or standalone `review.html`), one-click **Copy Post Pack** (Title + Caption + Hashtags), and unlock **Approve & Export** after watching.

---

## Architecture

```mermaid
flowchart LR
    A["Link or Local Video"] --> B["01 · FETCH\nyt-dlp audio-first + FFmpeg"]
    B --> C["02 · TRANSCRIBE\nWhisper.net (CUDA/Vulkan/CPU)"]
    C --> D["03 · HEAT\nRMS Loudness + Words/sec"]
    C --> E["04 · PICK\nGemini Pro CLI / REST API"]
    D --> E
    E --> F["05 · LAYOUTS\nOpenCvSharp4 Face Detection"]
    F --> G["06 · RENDER\nFFmpeg NVENC + Yellow ASS Captions"]
    G --> H["Clip Review Studio\nLocked Until Watched -> Approved/"]
```

### Solution Structure

```text
PeakCut.sln
├── src/
│   ├── PeakCut.Core/          # Reusable .NET 10 pipeline engine (Fetcher, Transcriber, Heat, Picker, Layout, Captions, Renderer)
│   ├── PeakCut.Cli/           # Fast terminal CLI (`peakcut run <link|file>`, `peakcut doctor`)
│   └── PeakCut.App/           # WPF Desktop Studio (animated splash, custom dark chrome, live heat graph, 9:16 review player)
├── tests/
│   └── PeakCut.Core.Tests/    # xUnit test suite covering heat peaks, ASS captions, layout geometry, JSON snapping, path escaping
└── assets/branding/           # App icon (.ico / .png) and vector SVG wordmark
```

---

## Quick Start

### Prerequisites
- Windows 10/11 with [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [FFmpeg](https://www.gyan.dev/ffmpeg/builds/) on `PATH` (`winget install Gyan.FFmpeg`)
- **Free Gemini API Key** from [Google AI Studio](https://aistudio.google.com/apikey) — paste it in **Settings** (or set `GEMINI_API_KEY`), or run in **Offline** local-heat mode with zero API key.
- `yt-dlp` and the OpenCV Haar cascade download automatically on first use.

### Run the Desktop App
```powershell
dotnet run --project src/PeakCut.App
```

### Run the CLI
```powershell
# Check installed tools & GPU setup
dotnet run --project src/PeakCut.Cli -- doctor

# Clip a local recording or YouTube/Twitch VOD
dotnet run --project src/PeakCut.Cli -- run "path/to/stream.mp4" --clips 4 --layout Auto

# Analyse only the first 20 minutes of a long VOD
dotnet run --project src/PeakCut.Cli -- run "https://youtu.be/..." --minutes 20 --clips 4
```

### Run Unit Tests
```powershell
dotnet test
```

---

## Tech Stack
- **Language & Runtime**: C# / .NET 10 (`net10.0` & `net10.0-windows`)
- **Desktop UI**: WPF with custom dark studio theme, animated equalizer splash screen, and smooth view transitions
- **Speech-to-Text**: `Whisper.net` (native `whisper.cpp` bindings with CUDA, Vulkan, and CPU runtimes)
- **Computer Vision**: `OpenCvSharp4` (Haar cascade face detection & stable median bounding-box framing)
- **Video Processing**: `FFmpeg` (hardware `h264_nvenc` + `libx264` fallback, `libass` word-level captions)
- **AI Orchestration**: Gemini CLI (headless JSON mode) & Gemini REST API (`gemini-3.8-flash` structured JSON schema)

---

## Author

Built by **[Tanzeef Ahamed](https://github.com/TanzeefAhamed)** · Licensed under MIT.
