# Changelog

All notable changes to **Project Cerebrum** will be documented in this file.

## [0.2.0] - 2026-12-20

### Added
- **Medieval Dynasty 2.7.0.5 support (single build for 2.1.1.2 + 2.7.0.5)** on Longhouse v0.2.0: item catalog now enumerates the live `DT_ListOfItems` table (619 rows; `Stone` → `Rock`, `Apple` → `APPLE` canonicalization handled by Longhouse.Game).

### Fixed
- Removed the bogus `minLonghouseVersion: 1.5.0` manifest/README requirement (Longhouse versions are 0.x); requires Longhouse `v0.2.0+`.
- Seeded NPC dossier inventories now use the 2.7.x `Rock` row instead of legacy `Stone`.
- `tools/deploy.ps1` auto-detects the 2.7.0.5 install first; README paths corrected to `Mods\ProjectCerebrum`.

## [0.1.0]

- Initial release: LLM-powered NPC conversations with persistent JSON memory, gameplay tool calling, daily ambient chatter, optional local TTS/STT.
