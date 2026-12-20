# Project Cerebrum

Dynamic LLM-powered conversations, persistent per-NPC JSON memory, gameplay tool calling, daily ambient chatter, and optional local TTS/STT for **Medieval Dynasty** via **Longhouse**.

## Requirements

- **Medieval Dynasty** (UE 4.27) — versions **2.1.1.2** and **2.7.0.5** are both supported by this build
- **Longhouse** `v0.2.0+`
- **.NET 8.0** runtime / SDK (for building from source)
- An OpenAI-compatible LLM endpoint (Ollama, LM Studio, OpenAI, DeepSeek, OpenRouter, Groq, Gemini) or local **Antigravity CLI** (`agy.exe`)

## Installation

### From Release / Build Script

1. Build and stage the mod:
   ```powershell
   powershell -ExecutionPolicy Bypass -File tools/deploy.ps1 -Configuration Release -Platform x64
   ```
2. Or deploy directly into your game's `Binaries\Win64` folder:
   ```powershell
   powershell -ExecutionPolicy Bypass -File tools/deploy.ps1 -Configuration Release -Platform x64 -CopyToGame -GameBinDir "<GameDir>\Medieval_Dynasty\Binaries\Win64"
   ```
3. You can also set the `LONGHOUSE_RUNTIME_DIR` environment variable if Longhouse is not located at `Y:\Longhouse\dist\Longhouse\Runtime`.

The deployed folder `Mods\ProjectCerebrum\` (inside the game's `Binaries\Win64`) contains:
- `Cerebrum.Mod.dll`
- `Cerebrum.Core.dll`
- `mod.json`

## Configuration & Providers

All settings are stored in `<ModDirectory>\config.json` and most can be edited live inside the game's **Mods (MCM)** menu:

- **Providers**: `Ollama`, `LM Studio`, `OpenAI`, `DeepSeek`, `OpenRouter`, `Groq`, `Gemini`, `Antigravity` (`local://agy`).
- **Per-Provider API Keys**: `ProviderApiKeys` isolates keys per provider so switching providers never sends one provider's key to another endpoint.
- **Prompt Templates**: `<ModDirectory>\prompts.json` is created on first launch and hot-reloaded automatically when edited on disk.
- **Language**: `ru` or `en` (controllable in MCM).

> [!WARNING]
> **Security Notes:**
> - API keys in `config.json` are stored in **plaintext**. Do not share or commit your `config.json` file.
> - When using the **Antigravity** provider with `AntigravitySkipPermissions = true` (default), `agy.exe` is invoked with `--dangerously-skip-permissions` in headless mode. Set `AntigravitySkipPermissions: false` in `config.json` if you want to disable this flag.

## Optional Local Voice (TTS & STT)

- **TTS (Text-to-Speech)**: Enable `EnableTts` in MCM and point `TtsEndpointUrl` (default `http://localhost:5002/v1/audio/speech`) to a local OpenAI-compatible WAV TTS server (e.g., Piper/Kokoro/XTTS wrapper). Voices are selected automatically by NPC age (`<14` child, `48+` elder) and gender.
- **STT (Push-to-Talk)**: Enable `EnableStt` in MCM, select your microphone in `Микрофон (STT)` / `Microphone (STT)`, and point `SttEndpointUrl` (default `http://localhost:8080/v1/audio/transcriptions`) to a local Whisper HTTP server. Hold **`V`** during dialogue to record, release to transcribe into the input draft, then edit or press **`Enter`** to send.

## Hotkeys (During Dialogue)

- **Click `[PC] - Диалог` / `[PC] - Dialogue`** or press **`Tab`**: Toggle free-text input mode.
- **`Enter`**: Send message (or confirm/cancel `Yes`/`No` / `Да`/`Нет` for pending gameplay actions).
- **`Esc`**: Cancel free-text input.
- **`Ctrl+V`**: Paste text from Windows clipboard.
- **`Up` / `Down`**: Cycle through your last 20 sent messages.
- **`V` (hold)**: Push-to-Talk voice input (when `EnableStt` is enabled).

Vanilla dialogue reply buttons remain active whenever free-text mode is off.

## Data & Logs Location

All runtime data is stored inside `<GameBinDir>\Mods\ProjectCerebrum\`:

- `config.json` — mod configuration
- `prompts.json` — editable system prompt & age speech rules
- `cerebrum.log` (rotates to `cerebrum.1.log` at `MaxLogSizeBytes`, default 5 MB)
- `saves\<SaveSlotId>\`:
  - `campaign.json` — save slot metadata
  - `rumors.json` — active settlement & valley rumors
  - `npcs\<NpcId>.json` — per-NPC dossier (profile, `KnowsPlayerName`, thoughts, summary, memories, dialogue history)

## Troubleshooting

- **Button `[PC] - Диалог` does not appear**: Verify Longhouse `v0.2.0+` is installed and check `cerebrum.log` for `UI_Dialogue_C Construct detected` and the `UeCompatibility` widget check.
- **LLM returns fallback replies**: Check `cerebrum.log` for endpoint URL, HTTP status, or timeout errors; verify Ollama/LM Studio/API key settings in MCM.
- **Corrupt `config.json`**: If `config.json` has invalid JSON, Cerebrum backs it up to `config.json.corrupt.<timestamp>` and regenerates defaults.
- **Microphone not working**: Select the specific microphone in MCM `Microphone (STT)` instead of Default, and ensure Windows microphone permissions are enabled.

## Smoke-Test Checklist

1. Launch the game and open **Mods** menu; verify Project Cerebrum settings appear.
2. Start a conversation with a named villager; verify `[PC] - Диалог` / `[PC] - Dialogue` appears above option 1 and vanilla buttons still highlight/work normally.
3. Press `Tab` (or click `[PC]`), type a message (test Cyrillic/Latin + `Ctrl+V`), press `Enter`; verify NPC replies without closing the dialogue.
4. Introduce yourself and verify `saves\<slot>\npcs\<npc>.json` records `KnowsPlayerName: true`.
5. Save/load another slot and verify memory isolation.
