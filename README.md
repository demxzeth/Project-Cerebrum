# Project Cerebrum

**Author:** `demxzeth`  
**Version:** `0.2.0`  
**GitHub:** https://github.com/demxzeth/Project-Cerebrum  
**Nexus Mods:** https://www.nexusmods.com/medievaldynasty/mods/175  
**Dependency:** [Longhouse](https://github.com/demxzeth/longhouse) `v0.2.0+` ([Nexus Mods #173](https://www.nexusmods.com/medievaldynasty/mods/173))

Dynamic LLM-powered conversations, persistent per-NPC JSON memory, gameplay tool calling, autonomous multi-NPC group dialogues with 3D spatial voice, daily ambient chatter, and Gemini Live / local TTS & STT for **Medieval Dynasty** via **Longhouse**.

## Requirements

- **Medieval Dynasty** (UE 4.27) — versions **2.1.1.2** and **2.7.0.5** are both supported by this build
- **Longhouse** `v0.2.0+`
- **.NET 8.0** runtime / SDK (for building from source)
- An OpenAI-compatible LLM endpoint (`Ollama`, `LM Studio`, `OpenAI`, `DeepSeek`, `OpenRouter`, `Groq`, `Gemini`) or local **Antigravity CLI** (`agy.exe`), and/or **Gemini Live** (`aistudio.google.com`)

## Installation

1. Install **Longhouse `v0.2.0+`** into `<GameDir>\Medieval_Dynasty\Binaries\Win64\`.
2. Build and deploy Project Cerebrum:
   ```powershell
   powershell -ExecutionPolicy Bypass -File tools/deploy.ps1 -Configuration Release -Platform x64 -CopyToGame -GameBinDir "<GameDir>\Medieval_Dynasty\Binaries\Win64"
   ```
   You can also set `LONGHOUSE_RUNTIME_DIR` if Longhouse is not at `Y:\Longhouse\dist\Longhouse\Runtime`.

The deployed folder `Mods\ProjectCerebrum\` contains:
- `Cerebrum.Mod.dll`
- `Cerebrum.Core.dll`
- `mod.json`

## Key Features in v0.2.0

- **Updated Default Provider Models**:
  - `Antigravity`: `gemini-4-hydrogen-low` (`local://agy`)
  - `OpenAI`: `gpt-6.1-sol`
  - `Gemini`: `gemini-4-hydrogen`
  - `OpenRouter`: `z-ai/glm-5.3:free`
  - `DeepSeek`: `deepseek-flash`
  - `Groq`: `openai/gpt-oss-120b`
  - `Ollama`: `qwen3:8b`
  - `LM Studio`: `local-model`
- **Unified Voice Engines**: Separate `VoiceOutputEngine` (`Off` / `GeminiLive` / `HttpTts`) and `VoiceInputEngine` (`Off` / `GeminiLive` / `WhisperStt`) selectors in MCM — use LLM + Gemini Live, text-only, or Gemini Live voice-only.
- **Autonomous Group Dialogues**: Up to 5 nearby NPCs converse autonomously with 3D spatial stereo voice attenuation (full at 3m, silent at 25m), relationship updates (`friend`/`rival`/`grudge`), and `Alt + E` to join.
- **In-Game Chat Routing (`Y`)**: Notifications, errors, transfers, and group dialogue lines are routed into Medieval Dynasty's vanilla in-game chat (with automatic fallback to native overlay toasts in menus).
- **Per-Save Onboarding Wizard**: 7-page beginner-friendly Welcome & Setup modal shown once per save (re-open anytime from **Mods → Project Cerebrum → Service & Diagnostics → Show Mod Guide**).
- **Collapsible MCM Categories**: Settings organized into 6 accordions (`Core (LLM)`, `Voice & Audio`, `Group Dialogues`, `Gameplay & World`, `Co-op`, `Service & Diagnostics`) plus `About & Links`.
- **Save Isolation (`save_<8hex>`)**: Each save/campaign gets an isolated folder with its own `prompts.json` and NPC dossiers (`<NPC_NAME> (<NPC_ID>).json`), plus stale `.tmp` cleanup.
- **Accurate Live World & Village Context (2.7.0.5)**: Real `StGameTime` (`Hour, Minute, Second, Day, Season, Year`), live weather, `BP_BaseCharacter_C.Ownership` villager recognition, village stock/demand/tax debt, family & pregnancy awareness, everyday village tasks (no gold, relation/mood/rumor rewards), merchant bargaining, NPC emotes, and toggleable **Developer Mode** (off by default).
- **Zero P/Invoke in `Cerebrum.Mod`**: All audio, hotkey, text input, and overlay calls run through shared `Longhouse.Butter` services.

## Hotkeys

- **`E` → `[Project Cerebrum]`** or **`Tab`** (in dialogue): Toggle free-text input mode.
- **`Enter`**: Send message.
- **`Esc`**: Cancel free-text input.
- **`Ctrl+V`**: Paste from clipboard.
- **`Up` / `Down`**: Cycle last 20 sent messages.
- **`V` (hold)** (in dialogue): Push-to-Talk voice input.
- **`F4`** (in active Cerebrum dialogue): Toggle NPC overlay profile card.
- **`Y`**: Open in-game chat history.
- **`Alt + E`**: Join an active nearby group dialogue.

## Data & Logs Location

Inside `<GameBinDir>\Mods\ProjectCerebrum\`:
- `config.json` — mod configuration (plaintext API keys — do not share!)
- `cerebrum.log` — overwritten cleanly on each game launch (rotates to `cerebrum.1.log` at `MaxLogSizeBytes`)
- `saves\save_<8hex>\` — per-campaign isolated memory, `prompts.json`, `onboarding_seen.flag`, `rumors.json`, `ledger.json`, `npcs\<Name> (<id>).json`
