# Changelog

All notable changes to **Project Cerebrum** are documented in this file.

## [0.2.0] - 2026-12-22

**Author:** `demxzeth` | [GitHub](https://github.com/demxzeth/Project-Cerebrum) | [Nexus Mods (#175)](https://www.nexusmods.com/medievaldynasty/mods/175)

### Added
- **Medieval Dynasty 2.7.0.5 support (single build for 2.1.1.2 + 2.7.0.5)** on Longhouse `v0.2.0+`.
- **Unified Voice Engine selectors** (`VoiceOutputEngine` / `VoiceInputEngine`: `Off`, `GeminiLive`, `HttpTts` / `WhisperStt`) with config schema v3 migration.
- **Autonomous multi-NPC group dialogues** (2–5 NPCs) with spatial stereo voice (`SpatialVoiceService`, quadratic attenuation 3m→25m), inter-NPC relationship graph, `Alt + E` join, and configurable provider (`Default` / `GeminiLive`).
- **In-game chat routing (`Y`)** via `ChatRoutingOverlayService` + `IGameChatService` with menu fallback to native overlay toasts.
- **7-page beginner Onboarding / Welcome Modal Wizard** shown once per save (`onboarding_seen.flag`), re-openable from MCM.
- **Collapsible MCM accordions** across 6 categories + **About & Links** (`demxzeth`, GitHub, Nexus `#175`).
- **Developer Mode toggle** (`EnableDevMode`, default `false`) hiding `[PC - DEV]` dialogue option unless enabled.
- **Dynamic non-gold village tasks** (`accept_village_task` / `complete_village_task`) with relation/mood/rumor rewards and everyday task support even in prosperous villages.
- **Accurate 2.7.0.5 world context**: real `StGameTime` (`Hour, Minute, Second, Day, Season, Year`), live weather, `Ownership` villager detection, real village stock/demand/tax debt, family & pregnancy awareness, and RU↔EN building aliases.
- **Per-save isolation**: `save_<8hex>` folders, per-save `prompts.json` with hot-reload, `<NPC_NAME> (<NPC_ID>).json` dossiers, and stale `.tmp` cleanup.
- **Zero P/Invoke in `Cerebrum.Mod`**: all Win32/WinMM calls moved to `Longhouse.Butter`.

### Fixed
- **NPC Card (`F4`)**: fixed white square HUD artifact and wrong-NPC bug; now only opens inside an active Cerebrum dialogue and toggles cleanly in the Longhouse overlay.
- **Audio stuttering & cutoff**: prebuffered 400ms chunks, wall-clock pacing, cached spatial updates on the Game Thread via `GetPlayerCharacter()` + `GetActorLocation()`, and waveOut drain wait.
- **Antigravity streaming stub**: `DialogueReplyGuard` preserves already-streamed replies on empty/error final chunks.
- **Merchant bargaining (`bargain_price_modifier`)**: fixed `IsPlayerOwnerOfItem?` vs `IsMarketSelling?` direction and sell multiplier formula.
- **NPC emotes & guiding**: switched to `PlayNpcEmote` with `PlayDialogueAnimation_BPI` fallback; added building arrival radius and stall detection in `CompanionAndWorldController`.
- **Log hygiene**: `cerebrum.log` starts fresh on every launch (`FileMode.Create`).
- **Updated default models** across all providers (`Antigravity`: `gemini-4-hydrogen-low`, `OpenAI`: `gpt-6.1-sol`, `Gemini`: `gemini-4-hydrogen`, `OpenRouter`: `z-ai/glm-5.3:free`, `DeepSeek`: `deepseek-flash`, `Groq`: `openai/gpt-oss-120b`, `Ollama`: `qwen3:8b`).

## [0.1.0]
- Initial release: LLM-powered NPC conversations with persistent JSON memory, gameplay tool calling, daily ambient chatter, optional local TTS/STT.
