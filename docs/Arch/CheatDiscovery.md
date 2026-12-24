# Experimental cheat discovery

Cheat discovery is a research tool. It finds where a game keeps a value by comparing snapshots of guest memory, and it can turn complete evidence into an NCL or YAML *preview*. It writes no memory, no patch file and no RPCS3 configuration. It is separate from the Official, Canary, Artemis/NCL and H-Canary patch sources and never feeds them.

Status: the window is in every build since 2026-12-19. Its title-bar button was removed on 2026-12-24 by the owner, because RPCS3 ships a Cheat Manager that already searches memory, filters results, follows pointer chains and writes values; Ctrl+Shift+F8 is now the only way in and is not advertised to users. `PortPub.ps1` publishes the read-only helper beside the program, and `PortChk.ps1` requires it. Reading a game's static data was checked on one real game. The memory map and the sweep over dynamic memory are tested against synthetic games only.

## Parts

| Part | Where | Role |
|---|---|---|
| Scanner | `Core/Svc/Discovery/MemoryScanner.cs` | First/Next scan over big-endian values, with caps and cancellation |
| Memory map | `Core/Svc/Discovery/GuestLogMemoryMap.cs`, `Core/Svc/Discovery/GuestMemoryLog.cs`, `Core/Svc/Discovery/GuestMemoryMap.cs` | What one boot's log says about guest memory |
| Sweep | `Core/Svc/Discovery/GuestSweep.cs`, `Core/Svc/Discovery/GuestSweepPlan.cs`, `Core/Svc/Discovery/GuestSweepCoverage.cs` | A scan over any amount of memory, one snapshot at a time |
| Storage | `Core/Svc/Discovery/MemoryCandidates.cs` | What a scan keeps |
| Trace | `Core/Svc/Discovery/ValueDiscovery.cs` | Controlled changes and unchanged controls of one boot |
| Pointers | `Core/Svc/Discovery/PointerDiscovery.cs`, `PointerSlotIndex.cs` | Chains from a module range to an address; each level collects only the slots that point into the 4 KiB pages it asks for, or keeps all slots once a level wants more than a quarter of them |
| Known chains | `Core/Svc/Discovery/PointerChainBook.cs`, `Core/Svc/Discovery/PointerChainStore.cs`, `App/Vm/DiscoveryKeep.cs` | The chains of one executable from boot to boot, their file, and what a closed window leaves to the next |
| Code analysis | `Core/Svc/Discovery/PpuDataFlow.cs`, `Core/Svc/Discovery/PpuCodeImage.cs`, `Core/Svc/Discovery/PpuStoreAnalysis.cs` | The stores in the game's code that write a found value, ranked with reasons |
| Patch drafts | `Core/Svc/Discovery/PpuPatchDraft.cs`, `Core/Svc/Discovery/PpuReferenceCheck.cs` | Unverified RPCS3 patch drafts from a leading store, and the measurement on known cheats |
| Export | `Core/Svc/Discovery/CheatExport.cs` | Evidence record, and NCL/YAML previews when the evidence is complete |
| Snapshot | `Core/Svc/Discovery/GuestSnapshot.cs` | What a snapshot is, its limits and its digests |
| Batch memory | `Core/Svc/Discovery/GuestBatchMemory.cs` | The bytes of one batch, used again for the next |
| Session | `Core/Svc/Discovery/GuestSnapshotSession.cs` | Acquires snapshots and decides whether they belong together |
| Helper transport | `Core/Svc/Discovery/GuestSnapshotHelper.cs`, `Core/Svc/Discovery/GuestSnapshotWire.cs` | Runs a caller-named helper and checks what it returns |
| Reader | `Script/PineHelper/PineSnapshot.cs` | Read-only PINE reads, in the separate helper process |
| Window | `App/Vm/CheatDiscoveryVm.cs`, `App/Vm/CheatDiscoveryVm.Analysis.cs`, `App/Vm/DiscoverySource.cs`, `App/View/CheatDiscoveryDlg.cs` | UI |
| Game start | `App/Vm/CheatDiscoveryVm.Launch.cs`, `App/Vm/Main.DiscoveryHost.cs`, `App/Application/GameLaunchUseCase.cs` | Starts the chosen game through the launch path of the NCL dialog |

## Snapshot contract

- The request names the game (serial, application version, PPU hash) and up to 128 ranges of at most 16 MiB together. A code range of at most 128 MiB is hashed, not kept.
- The boot is observed before and after the read. A different boot, game, version or executable rejects the snapshot. A second boot of the same game is another session, even with the same process and hash.
- Every requested byte is either in a readable region or in a listed unreadable range. Anything else is an incomplete snapshot and is rejected.
- `Paused` means every status check of the read saw the game paused, so its bytes belong to one moment. `Running` makes no such claim.
- A snapshot of an earlier generation is never current again. Cancelling, a timeout or a protocol error yields no snapshot.
- Snapshots live in memory only. No byte of guest memory is written to disk.

## Memory map

The log proposes and PINE proves. The log names allocations; a region is *confirmed* only when PINE returned its bytes, and only for the scan that reports it.

- The map follows the memory calls that RPCS3 logs: main memory, shared memory, virtual memory and the graphics table. The formats and their order come from the RPCS3 source at `5a561078`. No address of any game is in the code.
- A result line (`Allocated`, `Found`) is proof of success. `sys_mmapper_map_shared_memory` is logged before it runs, so such a mapping gives way to any proven allocation.
- A free withdraws the region. The same addresses allocated again are another allocation, named by the offset of its log line, and never continue an earlier result.
- Excluded: graphics memory, because reading a page that the emulator protects makes it flush; pages that were graphics memory during the life of their allocation, because `sys_rsx_context_iounmap` clears only the table (`sys_rsx.cpp`); memory younger than ten seconds; everything from `0xC0000000` on.
- A free ends that exclusion only from `0x20000000` on, where graphics memory always has 1 MiB pages. RPCS3 then clears the table and drops its protection (`_page_unmap` in `vm.cpp`, `on_notify_pre_memory_unmapped` in `RSXThread.cpp`). It does neither for 64 KiB pages, so below that address the exclusion lasts as long as the boot.
- A memory line that is not understood, or an allocation that overlaps a live one, withdraws all dynamic memory of the boot. Only the static data stays. This cannot be undone within the boot.
- A free without its allocation, or shared objects of several sizes, leave the map usable but make the total unknown. No percentage is shown then. The log does not say how large a mapping is, so the smallest created size is used.
- A stopped boot, another boot, or a truncated or replaced log ends the map. A log that cannot be read is an error, not an empty map.
- Thread stacks and the data of system modules are never named by the log. The window always lists them as not included. A log that reached its size limit falls silent; later allocations are then missing.

## Sweep

- Each batch is one snapshot with the limits and checks above. The map is read before and after every batch: a part that is not the same allocation both times is not read, or its bytes are dropped. After the last batch everything that changed meanwhile is removed from the result and counted as unread.
- Batches are read one after the other. Their values are not from one moment, even when every batch was read while the game was paused.
- A part is read with the few bytes a value needs from the next one, and only addresses before its end belong to it. Nothing is missed or found twice at a border.
- All batches are read into the same memory, one after the other. A result copies what it keeps, so the program never holds more than one batch beside its results.
- A refinement reads only the parts of pages that still hold candidates, and the gaps between them when that is cheaper than another request.
- Progress is bytes done out of bytes planned. Cancelling, a changed boot or a lost log keeps no partial result; the earlier result stays as it was.

## Storage and limits

- Each 4 KiB page keeps the smaller of two forms: an offset and a value for each candidate, or one bit for each slot beside one copy of the page. Pages whose values did not change are shared with the earlier result.
- One result keeps at most 288 MiB, two together 336 MiB. An unknown value that would exceed this is refused before anything is read.
- A result above 32 MiB also needs 1 GiB of free physical memory. Searching for a known value stays possible when an unknown one is refused.
- One snapshot still keeps the limits of the plain scanner: 16 MiB, 128 ranges and 4,194,304 candidates. The sweep does not raise them.

## Provenance

A session declares its provenance before it reads. A synthetic session accepts only servers that identify themselves as fake, and a field session accepts only servers that do not. A field session also needs `GuestFieldAuthorization`. The program creates it in one place only, when the user presses the window's consent button for the game it names. Field evidence is recorded, but NCL and YAML stay withheld for it until the owner has validated the workflow on a real game.

## Window rules

- A result belongs to the choices it was started with. Changing the type, filter, operand or upper bound during a scan cancels it and discards its result.
- Changing the value type clears the trace, because its candidates mean nothing under another type.
- A lost or changed boot clears everything that was found in it. Other failures keep the earlier result and say what failed.
- Pointer candidates belong to the snapshot they were found in.
- A closed window publishes nothing. It leaves its last finished result to the next window, in memory only and up to 32 MiB; a larger one is dropped and the next window says so.
- That result returns only after the user connects again, and only to the same game, version, executable and boot. It goes on in the session that read it. Another boot, or no emulator, drops it. The code image and the analysis are not kept.
- The list of candidates and the list of pointers show 200 rows. The texts beside them give the whole number and say when the list is only a part.
- The window never shows practice data. The offline practice game is a test source.
- Operands are numbers as the game shows them. Hex bytes are an option, and the only form for byte patterns.
- Each stage offers only the filters that the scanner accepts there.
- The goal (health, ammunition, money, points, experience, ability or any number) chooses a starting type and filter and shows advice. It knows nothing about a game. Choosing another goal clears the trace.
- The window says how much memory was searched, what was left out and why. When nothing is found it says that the value can be in a part that was not searched.
- Hex input, evidence details, pointers and the export record are under *Advanced details*, closed at first.

## Running game

The window observes the running game every two seconds while it is open. `GuestLiveGameReader` uses only:

- the single running RPCS3 process and its folder;
- that folder's RPCS3 log: title, serial, APP_VER, first PPU hash and boot identity;
- the writable PT_LOAD segments logged before that hash;
- the memory calls logged after the boot line;
- `config/ipc.yml` and the system's table of listening ports.

It needs no analysis of the RPCS3 folder in the main window, and the running game is always the one the log names, never the selected one. Memory is read only after consent. A changed boot or emulator process ends the session and clears its results.

The program never changes RPCS3 settings and never closes RPCS3.

## From address to instruction

When a search leaves one address, the window goes on by itself; *Find the instruction* repeats this for the selected row. Nothing is written to the game or to RPCS3.

- The slot: a fixed address when the value lies in the executable's writable segments, otherwise the last offset of each pointer chain from them (at most four offsets; `Analysis.Places` tells the user when more were found, and `PointerResults.More` when the pointer search stopped at a limit). Without either the window says that it cannot tell which instruction writes the value.
- Pointer chains are kept in `%LocalAppData%\R3Config\discovery`, one file for each serial, version, PPU hash and kind of session. The file holds offsets and the hashes of boots, never memory. A chain found again in a later boot of the same executable is reported as confirmed; one boot never confirms itself, also not through the file.
- One search keeps at most 4,096 chains, the shortest first, and one file 16,384. The chains seen last stay, and half of the places belong to confirmed ones.
- A file that is damaged, too large or of another game is refused as a whole, set aside as `.damaged`, and the user is told. A file that only cannot be read now is not replaced; its chains join the new ones at the next search. A failed save is told too.
- The code: the executable segments that the log lists before the PPU hash (`** Segment` lines whose `flags` allow execute and not write; `PPUModule.cpp` lines 2353 and 2528 at `5a561078`), read once per boot in batches of at most 16 MiB. The SHA-256 of the batches must equal the one the helper computed over the whole range in the same read, or nothing is analysed. The image is dropped with the boot.
- RPCS3 applies patches when it loads the executable, before it logs the hash. The `PAT` lines `Applied patch` for this PPU hash are counted (`bin_patch.cpp` line 1657); with any of them the code is not the original, and no draft is made.
- Ranking: every D-form store of the value's width and kind into the slot, except stack stores. The source of the stored register is followed backwards inside straight code: a load of the same slot followed by add or subtract (read-modify-write) ranks above arithmetic, copies, call results and constants. A change in the direction that the user's own searches saw adds weight; the opposite direction removes it. A store whose source cannot be followed says so.
- *Leading* needs a score of at least 90 and a clear lead over the second. Only a read-modify-write whose change goes the way the user's own searches saw the value go reaches 90: on real games hundreds of unrelated stores share one offset, and the shape of the code alone once named a wrong store. Otherwise the window says that it does not know which store changes the value. A leading store is a candidate, never a proof.
- Drafts exist only for a leading store: for health, ammunition and ability, and for values that fall, the store becomes a no-op (the value no longer falls there); for other values raised by a fixed number, that number is doubled. A store that also moves its base register, a too large number, or a store that does not lower the value is refused with its reason.
- A draft is RPCS3 patch format 1.2 for this PPU hash, serial and version, with the original words and the code's SHA-256 in its notes. It must pass the program's own patch reader and be undone byte for byte against the code image. It is shown read only: it is never written to an RPCS3 folder, never enabled and never applied. A store in shared code may also serve other objects; the draft says so.

## Starting a game

The window can start a game of the main window's list. It uses that window's selection, its RPCS3 and its checks, so a running RPCS3 blocks a second one at the click.

- The target is `%RPCS3_GAMEID%:` and the serial. RPCS3 resolves it itself: first the installed game in `dev_hdd0/game`, then the disc game or disc image in `games.yml` (`System.cpp` at `5a561078`). No game path is passed.
- `--no-gui` is added only when that `rpcs3.exe` stores the option. Otherwise RPCS3 starts with its window. `--headless` is never used: it shows no game.
- With `--no-gui` the IPC settings cannot be opened. A start is therefore refused while `config/ipc.yml` has the server off, and the window says what to do.
- The start is not a connection. The game must appear in the observation above, in the started process and with the chosen serial. Another serial in that process is refused; another process is an ordinary running game.
- If another game runs, the window names it and starts nothing. If the chosen game runs already, its session is used.

## Check while playing: off

The write watch (`Script/PineHelper/GdbWatch.cs`, `App/Vm/CheatDiscoveryVm.Watch.cs`) stays in the source, but `CheatDiscoveryVm.WatchOffered` is false: the window shows neither the start option nor the button, so no game starts with a debugger port. On 2026-12-23 one check left Unreal Tournament 3 (BLES00200) standing still on RPCS3 0.0.44-20772 although the emulator was told to go on; four later runs with a separate probe did not repeat it. The cause is not proved. Likely: two threads reach the watched stores together, RPCS3 records only the first (`pause_from`, `GDB.cpp` at `5a561078`), and the second keeps its pause flag. Before it is offered again, a made-up game with two writing threads must show the stop and its cure.

## Tests

- `R3Test.exe --cheat-discovery-only`: scanner, trace, pointers, PowerPC analysis and export. It also covers the view model, the game start, the closed window and the saved pointer chains.
- `R3Test.exe --snapshot-bridge-only`: the whole bridge over a fake PINE server and a changing synthetic game, including a pointer found in two boots, the code read with its fingerprint, and a draft that stops the synthetic game's value from falling.
- `R3Test.exe --code-analysis-only`: decoding, ranking with deceptive cases (repeated offsets, shared functions, values computed every frame, clamps), drafts, the measurement on known cheats, and the code ranges from the log.
- `R3Test.exe --memory-map-only`: the life of allocations, broken and replaced logs, and random lives against a table of pages.
- `R3Test.exe --sweep-only`: stored results against a plain search, batch borders, memory that changes during a scan, session loss, cancellation, budget and coverage.
- `R3Test.exe --sweep-measure`: not part of the run. `R3_MEASURE="166 Unsigned32 Unknown"` measures one case in its own process and checks its counts.
- `R3Test.exe --pine-helper-only`: helper allowlist, limits, faults, cancellation and process lifecycle.
- `R3Test.exe --pine-helper-exe <path>`: the process checks alone (read commands only, refused write input, exit codes, write watch) on any helper file, such as the shipped one.
- `R3Test.exe --store-faults-only`: also the file of pointer chains when it is locked, damaged, changed, of another game or full.
- `R3Test.exe --ui-gate-only`: also drives the window in both languages and themes, and checks the names a screen reader gets and the order of the Tab key.
