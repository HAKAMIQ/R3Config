# Changelog

## 1.0.0

### Added

* Play Game: a button in the main window starts the selected game directly, without the RPCS3 window (an RPCS3 without the `--no-gui` option shows its window). After settings, patches, cheats or a game setup were applied, R3Config asks whether to start the game now.
* Cheat Discovery: a window that searches the running game's memory for values you change, looks for the instruction that writes them and, when one clearly leads, shows a draft patch. It is experimental and does not find the instruction in every game. It also works for games without ready-made cheats. It only reads: the draft is not written to RPCS3 and not enabled. Closing the window keeps the search while the same game runs, and pointer paths are saved for each game version so that a later start can confirm them.
* Advanced tools: buttons for catalog information and catalog export.
* H-Canary targets: "Use This Game" adds the selected game again after it was removed.
* Screen readers announce status changes in the status bar, game setup, Runtime diagnostics, recommendation updates, Canary import, NCL import and H-Canary.

### Fixes

* Before "Analyze RPCS3 data" ran, the patch and cheat pages said that the game had no codes. They now ask for the analysis, and an unreadable patch file is named as the reason.
* When RPCS3 runs or another R3Config window writes, a refused change is explained in the chosen language instead of English.
* An NCL code that the game already has from Artemis was refused with a general message. The window now says so and names the two ways on.
* Screen readers name the rows of the settings, patches, cheats, notes, runtime and log pages and the choices of the NCL window; they were read as internal names.
* Screen readers name every row of the game list, the backups and the H-Canary lists, the sections of the advanced tools and the H-Canary buttons; some were read as internal names or not at all. The Tab key no longer stops on areas that only show text.
* The game list explains why a game is missing: only games added to RPCS3 appear, and it says how to add one.
* Screen readers name a new H-Canary target row that is not filled in yet.
* Tooltips use the same timing in every window: they appear after 0.6 seconds, close after 6 seconds and also explain disabled controls. Most controls used the slower Windows defaults before.
* Log diagnostics: a fault that RPCS3 logs while the game is already closing is shown as part of closing. It is no longer reported as a crash and no longer raises the crash notice.
* Log diagnostics: a documented RPCS3 issue is suggested only when it names the same game or its exact log text matches, and only for the builds it affects. Ordinary offline network messages no longer point to the RPCN issue #19262. A text that only says "access violation" or "verification failed" is a similar report at most.
* Log diagnostics: the fixes of RPCS3 issues #19262 (build 19795) and #19483 (build 19989) are recorded.
* The version of an RPCS3 that was built locally is read from its log. It is never taken for an official build.
* Cheat Discovery: the pointer search needs far less memory (at most 20 MiB instead of about 290 MiB beside the searched memory, measured on one real game) and takes a fifth to a third of the time.
* Cheat Discovery learns from two typed numbers whether a value falls or rises; before, only the Decreased and Increased searches counted.
* Cheat Discovery says when only some of the places that hold the value were analysed, and when the pointer search stopped at a limit.
* Log diagnostics: a log with more than 500 different events no longer hides a crash that comes after them, and the report says when events are missing instead of claiming that there are no problems.
* Recommendation updates: the change log title shows how many entries exist when the table shows only the newest 400.
* Build-dependent settings check the installed RPCS3 build again when they are written, so an RPCS3 that was replaced after the analysis is refused.
* An RPCS3 process whose path Windows does not let R3Config read is no longer taken for the selected RPCS3 and is never closed.
* NCL evidence is read from RPCS3 logs up to 256 MiB (was 64 MiB) without loading the whole log into memory.
* An exported catalog is flushed to the disk before it replaces the old file.
* A damaged interface language file (ui.json larger than 64 KiB or not valid UTF-8) no longer stops startup with an unexpected-error message: R3Config falls back to Arabic, as it already did for malformed JSON.
* Fingerprint capture closes RPCS3 as soon as the selected game's PPU executable hash appears in RPCS3.log, instead of keeping the game running for one more minute. Canary patches that only target SPU hashes still keep the one-minute window.
* Artemis cheats show "Launch game to verify" when the game's PPU executable hash is unknown, so the hash can be captured and the cheats verified without a manual RPCS3 run.
* "Verify fingerprint again" on a Canary fingerprint mismatch now works: after confirmation it relaunches the game and replaces the saved fingerprint. Its panel was hidden and the button was always disabled before; it is now hidden only while RPCS3 is running or a capture is in progress.

## 0.1.1

### Fixes

* Advanced tools → Data updates: the change table no longer scrolls sideways or hides part of the Source column in the Arabic interface at the default window size when the Windows Region uses a wider date format (for example English (United States) with AM/PM).

### Documentation

* README: the package is self-contained and needs no .NET installation, the SHA-256 is published on the release page and as an attached `.sha256` file, and the Arabic text matches the English.

### Build

* GitHub Actions now runs the release verification and a CodeQL security scan on every push and pull request.

## 0.1.0

### License

* R3Config is free and open source under the GNU GPL v3 or later. There is no Trial, Premium, activation, licensing service, or device identification; every feature works offline for everyone.

### Safety

* The official `patch.yml` stays read-only when the RPCS3 folder is reached through a junction.
* The cross-process writer lock is held by a dedicated thread for the whole session, so it can no longer be released early when a worker thread ends, and a lock failure blocks the write instead of closing the app.
* A configuration or patch write that fails before touching any file no longer leaves an unused backup snapshot behind.
* Catalog export only writes `.json` files and replaces the chosen file instead of writing through a hardlink.
* The portable package check now requires every shipped data file and the GPL-3.0 license text.

### Recommendation updates

* The recommendation database updates quietly from the official RPCS3 config API into a local layer under `LocalApplicationData`; the bundled `cat.json` stays read-only and is the fallback. Unmatched, unsupported or conflicting values are held for review instead of applied.
* Synced recommendations are never pre-selected and are applied only through the existing preview, guard, backup and rollback path.
* Advanced tools → Data updates: automatic updates (on by default; off stops every automatic request), silent notifications by default, Check now, source status and a change log with old/new values and source links.
* The RPCS3 Wiki source is implemented (recent changes, revisions, reconciliation) but reports Blocked while the Wiki answers automated requests with a Cloudflare challenge.

### AppFlow

* Preserved the public compatibility API and added architecture guards to keep `App/Flow.cs` delegation-only.

### Settings

* Moved settings to `LocalApplicationData` with safe legacy migration, canonical paths, bounded persistence, locking, and corruption/concurrency protection.

### H-Canary

* Hardened discovery-state persistence, validation, locking, and malformed-state handling while preserving fingerprint and saved-binding behavior.

### R3Test

* Split the former monolithic `Program.cs` into focused test suites and shared test infrastructure while preserving behavior and CLI modes.

### Artemis

* Hardened provenance, archive/path validation, transactional writes, recovery, rollback, and external-change protection.
* Added the reviewed 23-rule dependency overlay while keeping ChiDreams as the only bundled executable Artemis source.

### UI and localization

* Improved Arabic/English bidirectional layout, patch actions, selection, ToolTips, Canary presentation, and H-Canary workflow.
* Refined Arabic RPCS3/Artemis notes while preserving technical terminology.
* Displayed dates (backup list, backup saved/restore/delete messages, recommendation update times) now follow the Windows Region format and calendar, captured at startup before the interface language is applied, and are always shown in local time. Dates inside Arabic sentences stay left-to-right. The interface language culture, number formatting, logs and every written file are unchanged; a Region change applies on the next launch.

## 2026-08-09

* Updated UI theme architecture guidance and release/RPCS3 integration contracts.

## 2026-08-08

* Corrected trusted `PARAM.SFO` test fixtures.

## 2026-08-07

* Hardened runtime, staging, mutation, input, security, patch-state, ToolTip, and selection regressions.

## 2026-07-30

* Fixed Canary runtime-key activation and added safe one-time PPU fingerprint capture.
