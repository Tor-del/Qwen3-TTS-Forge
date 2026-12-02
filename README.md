<p align="center">
  <img src="Studio/Assets/QwenTtsStudio.png" width="104" alt="Qwen3 TTS Forge icon">
</p>

<h1 align="center">Qwen3 TTS Forge</h1>

<p align="center">
  A local Windows studio for creating voices and turning books, scripts, and other long-form text into speech with Qwen3-TTS.
</p>

<p align="center">
  <a href="https://github.com/Tor-del/Qwen3-TTS-Forge/actions/workflows/windows-installer.yml"><img src="https://github.com/Tor-del/Qwen3-TTS-Forge/actions/workflows/windows-installer.yml/badge.svg" alt="Windows installer build status"></a>
  <a href="https://github.com/Tor-del/Qwen3-TTS-Forge/releases">Releases</a> ·
  <a href="https://github.com/Tor-del/Qwen3-TTS-Forge/issues">Report an issue</a>
</p>

## Quick start

1. Download `Qwen3TtsForge-Setup-x64.exe` from [Releases](https://github.com/Tor-del/Qwen3-TTS-Forge/releases). For a build from the current source, download the **Qwen3TtsForge-windows-x64** artifact from a successful [Windows installer run](https://github.com/Tor-del/Qwen3-TTS-Forge/actions/workflows/windows-installer.yml).
2. Run the installer and open **Qwen3 TTS Forge** from the Start menu. The installer includes WinUI 3 and the .NET runtime.
3. On the first launch, Forge looks for Python, PyTorch, FFmpeg and cached models. Use the **Engine** tab to download missing components or point Forge to an existing model folder.
4. Open **Studio**, enter text or import a book from the project menu, and assign voices to the text. Select **Generate speech**.

Forge supports Windows 10 version 2004 or later and Windows 11 (x64). It can run with NVIDIA CUDA or on CPU. Downloads require internet access. Synthesis runs on your computer once the required models and dependencies are available.

## Studio and voices

| Voice mode | How to create a voice |
| --- | --- |
| **CustomVoice** | Choose a built-in Qwen speaker and optionally describe the delivery. |
| **Voice Design** | Describe the voice you want to generate. |
| **Voice Clone** | Record or load a 1–60 second sample. Add a transcript that matches the sample when available. |

- Eight starter voices in English, Russian, and German are configured for **Qwen3-TTS Base 1.7B**. The voice library also supports compatible 0.6B models and an optional 1.7B Russian stress-mark model.
- Import TXT, Markdown, FB2, zipped FB2 or DRM-free EPUB. Preview a book, select chapters, and use the chapter panel to navigate within Studio.
- Assign voices to specific text ranges. Search the full voice list and pin frequently used voices to **Favorites** for quick access.
- Preview ready segments while synthesis continues, pause and resume, regenerate individual segments, and export selected segments or an entire recording as WAV, MP3 or FLAC.
- A `.q3fp` project stores its text, chapter markers, voice assignments and completed audio. Enable **Include voice samples in project** to bundle samples with a project. Export individual voice profiles as `.q3fv`.

The application is available in English and Russian. Language, theme, hardware information and update checks are available under **About**.

## Local API

Enable the API in its tab and copy the base URL and key. The default local URL is `http://127.0.0.1:8765/v1`. Network access is optional and uses HTTP. Use that mode on a trusted network.

| Method | Endpoint | Purpose |
| --- | --- | --- |
| GET | `/v1/models` | List model IDs. |
| GET | `/v1/audio/voices` | List saved voices enabled for API access. |
| POST | `/v1/audio/speech` | Generate speech in WAV, MP3, FLAC, Opus, AAC, or PCM. |

Example using the OpenAI Python SDK with `QWEN_API_KEY` set in the environment:

```python
import os
from openai import OpenAI

client = OpenAI(base_url="http://127.0.0.1:8765/v1", api_key=os.environ["QWEN_API_KEY"])
with client.audio.speech.with_streaming_response.create(
    model="qwen3-tts-customvoice",
    voice="Vivian",
    input="Welcome to Qwen3 TTS Forge.",
    response_format="wav",
) as response:
    response.stream_to_file("speech.wav")
```

Pass a `studio-…` voice ID returned by `/v1/audio/voices` to use a saved voice. Select `qwen3-tts-clone` for Base 1.7B or `qwen3-tts-clone-0.6b` for Base 0.6B. For Qwen-specific request options such as `language`, use JSON directly or `extra_body` in the SDK.

For lower time to first audio, enable **Stream PCM audio as it is generated**, apply the API settings, and request `response_format: "pcm"` at `speed: 1`. Read the response incrementally to play 24 kHz mono, signed 16-bit little-endian PCM as each segment finishes.

## Build from source

The installer build requires the .NET 10 SDK and Inno Setup 7 on Windows. Run:

```powershell
.Build-Installer.ps1
```

The installer is written to `dist`. To start from source instead, put [uv](https://docs.astral.sh/uv/getting-started/installation/) and [FFmpeg](https://ffmpeg.org/download.html) in PATH, run `.Setup.ps1` (add `-Cpu` for CPU-only PyTorch), then open `Start.cmd`.

Forge recognizes the Hugging Face model cache and the `HF_HOME`, `HF_HUB_CACHE` and `QWEN_MODEL_DIR` settings. You can also set `QWEN_PYTHON`, `QWEN_FFMPEG`, or `QWEN_PORT` when you need to override detection or the default API port.

### Release workflow

GitHub Actions builds an x64 installer and SHA-256 checksum for pull requests and pushes to `main`. A push of a matching `vMAJOR.MINOR.PATCH` tag publishes those files to GitHub Releases. Before tagging, make sure the application project and installer declare the same version.

## Credits

Qwen3 TTS Forge is maintained by [Tor-del](https://github.com/Tor-del). Speech synthesis uses [Qwen3-TTS](https://github.com/QwenLM/Qwen3-TTS) by the Qwen team.
