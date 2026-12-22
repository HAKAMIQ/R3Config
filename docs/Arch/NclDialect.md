# Legacy NCL dialect compatibility

R3Config treats legacy NCL syntax as a source-format compatibility problem, not as permission to emit an RPCS3 patch.

## Dialects

`NclDialect.NetCheat453` preserves the NetCheat 4.53 semantic model used by the phase-one parser tests.

`NclDialect.ArtemisPs3` models the ArtemisPS3 source structure used by the bundled `USERLIST` corpus (layer 3 below). It reports, but does not reproduce, where the legacy GUI/PRX path executes the same text differently.

The two dialects are intentionally distinct. Syntax that looks similar is not assumed to have identical runtime behavior.

## Semantic layers

The same NCL text has five meanings. A converted patch claims only layer 1.

1. **R3Config normalized conversion semantics.** What R3Config converts. Each source line is trimmed, `/* */` comments are removed, hex digits are read case-insensitively and the address token is read at its full length. Opcode meanings follow the NetCheat 4.53 executor table in `NclConversion.md`.
2. **NetCheat453 semantics** (`NclDialect.NetCheat453`). The NetCheat 4.53 executor model. For opcode 0 it equals layer 1.
3. **ArtemisPs3 textual semantics** (`NclDialect.ArtemisPs3`). The ArtemisPS3 source rules below applied to normalized lines. This is what the ArtemisPs3 dialect parses; it is not a statement about what legacy Artemis does at runtime.
4. **Legacy Artemis PRX behavior** (Dnawrkshp/ArtemisPS3 183ba3cb, GUI `codes.c` and PRX `main.c`). What the shipped tool executes. It differs from layer 3 where the GUI does not trim (a code line with a trailing space or a trailing comment fails `isCodeLineValid` and is deleted), where PRX `ReadHex` mis-decodes lower-case hex digits, and where the PRX reads exactly 8 address characters. R3Config does not copy these differences into a patch; `NclArtemisLegacyCompat` reports them.
5. **Undefined behavior.** Legacy behavior with no defined result, such as a line of 100 or more characters copied into the PRX `lineBuf[100]`. R3Config never claims equivalence with undefined behavior.

## ArtemisPS3 source rules

The Artemis compatibility projection is based on the shipped ArtemisPS3 source behavior:

- modern source segments are terminated by `#`; the GUI reader treats `#` as a break and discards the remainder of that physical line,
- a modern segment is `name`, then constant-write state, then raw code/metadata lines,
- author-like text is not a structural field in the Artemis reader,
- constant write is true when the state begins with `1`, `T`, or `t`; other values are false rather than parser errors,
- `[Z]`, `[ZZ]`, and longer `Z` option tags are retained as explicit option-selection requirements,
- before execution Artemis substitutes selected option values, strips multiline comments, and removes lines rejected by its `isCodeLineValid` gate,
- non-executable descriptive text is retained as metadata and is not mislabeled as an executable opcode failure,
- Artemis opcode `6` redirects the next operation address; its PRX path does not use the NetCheat mode semantics for rewriting the next value,
- `B` find/replace permits original and replacement byte patterns of different lengths,
- malformed executable-looking hex still fails closed in R3Config rather than relying on undefined/truncating runtime behavior,
- R3Config trims each line before the `isCodeLineValid` gate, so a code line with surrounding whitespace or a trailing comment stays executable (layer 1); legacy Artemis deletes it (layer 4),
- diagnostics and operations carry the physical source line; blank lines inside a cheat body do not shift later line numbers.

## Opcode 0 legacy compatibility (D7)

Owner decisions D7-CAT, D7-N and D7-L keep the layer 1 conversion unchanged: no address, value or eligibility changes. Where layer 4 or 5 differs, the Preview result shows a notice and Details list each line. Measured over the shipped corpus (2910 entries, ArtemisPs3, opcode 0 lines that R3Config parses):

| Legacy finding | Operations | Cheats | Cheats converted today | Meaning |
| --- | --- | --- | --- | --- |
| `LineDropped` | 1036 | 218 | 218 | legacy Artemis runs none of these lines; R3Config converts them |
| `ValueDiffers`, `AddressDiffers`, `AddressTokenLength` | 27 | 25 | 21 | legacy Artemis writes a different value or address; the patch follows the text, so it is not legacy-equivalent |
| `LineBufferOverflow` | 223 | 119 | 116 | undefined in legacy Artemis; the decoded bytes are the textual ones |

Changing the eligibility of any of these cheats requires a separate owner decision. Other opcodes are not characterized by this overlay.

## Opcode B fidelity (D6, D7-L)

`NclFindReplaceQualifier` has two fidelities. `StrictPrx` accepts only text whose pinned-PRX meaning is defined. `NormalizedText` also reads a B line of 100 or more characters by its textual meaning, adds `LegacyRuntimeHazard` and requires `LegacyRuntimeConfirmation`, which no offline or PINE evidence can supply, so such a cheat is never `ProvenStaticEquivalence`. Every other defect stays strict in both fidelities. Production converts no Opcode B cheat (D2(a)); both fidelities are measured by `--ncl-findreplace-only`.

## Source encoding

The bundled Artemis corpus is decoded as strict UTF-8 first. If strict UTF-8 fails, R3Config uses an explicit Windows-1252 byte mapping. Replacement-character decoding is not accepted as conversion evidence.

The audit records each file that required the Windows-1252 fallback.

## Verification statuses

The verifier separates:

- `OfflineStaticCandidate`,
- `RuntimeEvidenceRequired`,
- `ConstantRuntimeRequired`,
- `OptionSelectionRequired`,
- `NonExecutableMetadata`,
- `Unsupported`,
- `Invalid`.

`OptionSelectionRequired` is fail-closed: no operation containing unresolved option placeholders may advance to RPCS3 conversion.

`NonExecutableMetadata` is not a cheat conversion candidate and is never emitted as an RPCS3 patch.

`OfflineStaticCandidate` still requires exact game identity, executable/module hash evidence, address mapping, and RPCS3-equivalent validation before a patch may be emitted.

## Runtime boundary

This phase adds no process memory access and no runtime writes. Runtime evidence remains a later isolated helper-process concern.
