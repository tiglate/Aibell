# HE-AAC SBR implementation plan for the managed AAC decoder (PS later)

This is a plan only. Paths are relative to the repository root. Code anchors are `file:line` on `main` @ dfb45d6.

**Conventions**
- "p" means a **physical** page of `ISO14496-3-2009.pdf`. Subpart 1: physical = printed + 14 (verified: printed 35 Table 1.11 → p49; 36 → p50; 50 → p64; 52 → p66; 56 → p70). Subpart 4 (all of it, not just 4.6.18): physical = printed + 476 (Table 4.82 printed 53 → p529; PCE 4.5.1.2 → p530; DRC 4.5.2.7.5 → p585; 4.5.2.8.2.2 printed 117 → p593). Subpart 8: physical = printed + 1100.
- **Errata.** `HE-AAC-Technical-Errata.pdf` (user-supplied, user-approved) compares the 2009 text with a widely used decoder ("the examined decoder"). Its items are cited as "Errata Dn" (departure), "Errata Cn" (clarification) and "Errata Ln" (latitude); a bare "Dn" always means a plan decision in §1.1. The errata cites **printed** pages; translate them with the offsets above. Policy: §1.2.
- **Clean room.** Only the spec and the errata are used. ffmpeg (`aac`, `aac_fixed`), GStreamer `faad` and fdkaac run only as external black-box processes. No decoder source is read or recalled, and nothing is linked.
- **Equations.** spec.txt is garbled for formulas. Every equation is implemented from the PDF page image of the cited page, and code review checks each one against that image.

---

## 1. Goal and scope

**Goal:** decode HE-AAC v1 (AAC-LC core plus SBR) in `src/Aibell.Audio.Aac` at full quality, using high-quality (complex) SBR, through every container the LC decoder supports: ADTS, MPEG-TS/HLS and MP4.

**In scope:**
- ASC signalling (explicit and implicit);
- the SBR bitstream (Tables 4.62-4.74);
- frequency tables, the time/frequency grid, envelope and noise decoding;
- the 32-band analysis and 64-band synthesis QMF;
- HF generation and HF adjustment;
- SCE, CPE (coupled and uncoupled), independently switched CCE (Errata Table 5), LFE and multichannel;
- downsampled (equal-rate) SBR, slice S9 (Errata D2/D5);
- output-format plumbing (rate, frame length, timing, seek);
- turning it on for the inspector, HLS ranking and the curated radio list.

**Later phase:** Parametric Stereo (HE-AAC v2, Subpart 8, **unrestricted tool**, Errata L2). v1 parses past `ps_data`, already emits two equal channels for mono SBR (D15, Errata C1) and builds the seams PS needs (§7).

**Out of scope:**
- Low-power SBR (4.6.18.8). PS cannot run on it (8.A.3, p1166), and nothing needs it.
- 960-sample framing (future note under D13: Errata D13, Table 4 960 rows, L1 960 preroll).
- LATM/LOAS. **Future LATM notes:**
  1. With audioMuxVersion 0 there is no separately declared ASC length (`bits_to_decode()` = 0, 1.6.3.10 p61), so only the leading AOT 5/29 form signals SBR there (1.6.5.2 item 2.B "shall not be used for LATM with audioMuxVersion==0", p65).
  2. The length-bounded LATM path (an ASC bit length is signalled) enables the Errata D1 tail search.
  3. Per Errata C16, a LATM configuration may carry either form.
  4. Errata D17: support only one program and one layer. Once initialised, install a newly read ASC only when the core sample rate or channel configuration changes; an update confined to SBR/PS settings at the same core rate and chCfg does not trigger replacement. A mid-stream join needs the current StreamMuxConfig plus active SBR/PS headers. This is a departure from the 2009 StreamMuxConfig (1.7.3), which can describe multiple programs and layers.
  - So the ASC parser API takes an optional bit length (`Parse(data, int? bitLength)`), letting LATM reuse the Errata D1 search later.
- ER and scalable cores.
- **Recorded future departure, not in this plan's slices: Errata D18 in-band PCE** (see D16 in §1.1).

### 1.1 Decisions

| # | Decision | Reason |
|---|---|---|
| D1 | **Output rate by look-ahead** (1.6.5.3 option a, p66-67). Plain LC never enters the QMF. An explicit ASC (AOT 5/29, or 0x2B7 with sbrPresentFlag=1 and ext ≠ core) commits immediately; an equal-rate tail is deferred (Errata D2, §4.2). sbrPresentFlag=0 forbids SBR and its fills are ignored (1.6.5 Note 2, p66). **Implicit ADTS/TS commit inside the first block whose element loop completes:** the first associated SBR FIL in that block latches, allocates the processor and is then parsed (an *ownerless* fill does not latch, Errata D4; a black-box probe confirms, §4.3). Since SBR runs after `FinishChannels`, block 0 already comes out at 2×, and nothing is re-fed. A block that throws, or a `Conceal`, never commits (a failed decode produces no frame). **Implicit MP4** decodes up to the first completed packet (normally packet 0) only, in `CoreOnly` mode (detect only, no latch), and then calls `ConfigureOutput`: the same first-frame lock as ADTS. **Errata D4 departure:** only the first completed block can activate implicit SBR; a payload first seen in block 1+ is ignored for this configuration and counted (`SbrIgnoredFills`). ISO 1.6.5.3 (p66-67) prescribes no locking rule. Equal-rate tail forms are deferred to the first block too (§4.2, Errata D2). Late SBR is never re-primed (Q4 resolved). | Option (b), always 2·fs, would break every LC fixture, the 50 dB conformance gate and the bit-exact LC seek test. Re-feeding frame 0 is impossible: `AdtsFrameReader.LastFrame` (:31) is overwritten by the next read, `Prime` has already delivered the block, and network streams cannot rewind. Errata D4: the examined decoder locks on the first frame. |
| D2 | **The latch is permanent.** Once committed, the rate and frame length never change. Frames with no header yet, no SBR payload, a parse error or a failed requirement run **upsample-only**: X = X_Low(k,l+2) for k<32 and 0 above (4.6.18.5, p721; Errata C10: crossover 32 and an empty generated range, QMF timing and history preserved). The CRC never gates decoding (D10, Errata D6). All delay lines keep running. **The fallback is sticky per element (Errata D7):** once an element falls back for a damage reason (D10) or reaches processing with no fresh SBR payload, `hfEnabled = false` (equivalently headerSeen = false) and HF reconstruction restarts **only** in a frame that carries a usable header (bs_header_flag=1 and table derivation/requirements pass). A headerless payload while disabled is parsed for syntax and budget but not applied, and is counted (`SbrInvalidFrames[AwaitingHeader]`). A header that restores HF is treated as reset=1 for the §3.3 state rows (refill G_Temp, indexNoise=0, E′/Q′ invalid). Counted in `SbrHfDisabledFrames`. Whether the previous frame's Y′ overlap still contributes to slots l < lTemp of the first fallback frame (Errata D7 "prior overlap and synthesis history can still contribute to the first fallback samples") is decided by the S5 probe. **Every upsample-only frame leaves k′x=32, M′=0, bsco′=0 and lTemp=0** (as if t′E(L′E) = numTimeSlots). Otherwise the next SBR frame's X_Low slots 0..7 would be masked by a stale k′x and leave a 384-sample hole in the core band (p720). A late SBR fill after the format is published is ignored and counted (`SbrIgnoredFills`). `Reset()` and seeks keep the latch; an sfIndex/chCfg change clears it, after which the commit rule is re-evaluated on the first block. This matches Errata D4 ("reconfiguration is a separate event and can reopen detection") and the non-LATM part of Errata D17 (an SBR/PS-only change at the same core rate and chCfg does not trigger replacement). | Errata D7, C10. |
| D3 | **High-quality SBR only**, for every SBR stream including those without PS. | PS needs HQ. Matches the examined behaviour (Errata L4; Table 1.12 text after the notes, p50: LP "may" be used without PS). |
| D4 | **Rate policy without profile ceilings (Errata D5).** Dual rate Fo = 2Fc whenever SBR is active and ext is unset or = 2Fc (an unset ext defaults to 2Fc when SBR is discovered); downsampled Fo = Fc when ext = Fc (QmfSynthesis32, S9, Errata D2/D5, 1.6.5.4 p67); no profile-level cap. Cores above 48 kHz (64/88.2/96 → Fg 128/176.4/192 kHz) are accepted, because FsSBR = 2·map(core) lands on Errata D8's discrete internal rates (§4.2). The extension rate selects only the synthesis mode (Errata D5): ext < 2·Fc → Downsampled (Fo = Fc, QmfSynthesis32); ext ≥ 2·Fc or unset → DualRate (Fo = 2·Fc). Fo is always Fc or 2·Fc, and an ext ∉ {Fc, 2·Fc} is never refused. It is counted in `SbrNonstandardExtensionRate` (ISO distinction: 1.6.5.3/1.6.5.4 expect the signalled extension rate as output). The Errata D2 equal-rate-tail deferral applies only to ext == core. ISO distinction: `SbrOutputAboveLevelCap` when Fo > 48 kHz (Tables 1.11/1.12, p49-50: levels 2-4 cap SBR output at 48 kHz and mandate downsampled SBR for cores > 24 kHz; 1.6.5.3 p67 limits implicit 2× to the level maximum). | The player resamples anyway, so a 48 kHz cap buys nothing; compatibility with the examined decoder takes precedence (§1.2). Downsampled fixtures come from fdkaac `-s 1` (§6.2). |
| D5 | **`public enum SbrHandling { Reject, CoreOnly, Decode }` replaces `bool RejectSbr`** (AacDecoder.cs:71). The default stays `Reject` until S8. The inspector and the MP4 look-ahead use `CoreOnly`. Tests opt in to `Decode` through `internal` container overloads (§4.4). | S2-S7 can merge without changing what users hear. |
| D6 | **`SampleRate` stays the core rate, and `const FrameLength = 1024` stays** (AacDecoder.cs:10). Add `OutputSampleRate`, `OutputFrameLength` (1024 or 2048) and `OutputChannels`. | Network seek (AacPcmSource.cs:289) and `BuildIndex` keep working in core frames. S2 adds a grep checklist instead of a rename. |
| D7 | **Separate SBR output buffers**, `float[8][2048]`, owned by `SbrProcessor` and allocated at latch. `GetChannel` and `MixToStereo` read through one selector: `sbrOut` when latched, `output` otherwise. | LC gets no extra memory and no copy. |
| D8 | **Bounded, non-throwing `BitReader` mode for SBR.** `BitReader(data, startBit, endBit, soft: true)`: a read past `endBit` returns zero bits and sets a sticky `Overrun` flag. The SBR parser checks the flag at each syntax-table boundary and returns a status. No exceptions on the SBR path. The main reader still does `Skip(count*8)`. | It can never read into the next element, it does not allocate or throw on damaged frames (AacDecoder.cs:4-5 contract), and `ps_data` reuses it. |
| D9 | **An independently switched CCE (`cce.Independent`, AacDecoder.cs:351) is an SBR owner (Errata C2 Table 5).** Its following FIL(EXT_SBR) is parsed with the **single-channel** syntax (sbr_single_channel_element), and the CCE gets its own SbrElement/SbrChannel (header, tables, analysis x[320], HF state, a QmfSynthesis64 v[1280] and a 2048-sample time buffer). The CCE's core time signal (`cce.Time`, :421-427) goes through analysis → HF gen/adj → synthesis like an SCE, and only then is mixed into its targets in the time domain at the output rate: sbrOut[target][n] += factor·cceSbrTime[n] for n < OutputFrameLength, with the same `factor` as :455-461 (list 0 → 1, else GainFactor). In SBR mode the core-rate add at :451-461 is skipped; LC mode stays byte-identical. An independent CCE with no following SBR FIL takes the plan-D2 / Errata-D7 fallback path (delay-matched QMF path); it is not refused. A dependently switched CCE stays as it is (added before SBR) and still clears the owner. Counted in `SbrCceElements`. | 4.5.2.8.2.2 (p593-594, spec.txt 40783-40801): "The time domain mix of an independently switched CCE is done after SBR decoding." Table 4.64 (p518) has no CCE case; the errata supplies the single-channel syntax. |
| D10 | **Damaged SBR data** (overrun, failed header requirement, invalid grid, a failed position-dependent range check (Errata D10, S4), a time delta without valid history): that element falls back to upsample-only **and stays there until the next usable header** (D2, Errata D7), E′/Q′ history becomes invalid, a statistic with a reason is counted, and nothing is thrown. **The SBR CRC (type 14) is consumed and never acted on (Errata D6):** header and data are used exactly as if it matched; `SbrCrc.cs` still computes CRC10 and counts `SbrCrcErrors` as a diagnostic only. ISO 4.5.2.8.1 (p588) defines the check; compatibility mode does not act on it. A core `AacException` still aborts the block as today. | Envelopes are not repeated: the errata's fallback is the QMF path without HF generation (Errata C10, Errata D7). |
| D11 | **`Reset()` (seek)** keeps each element's last header, tables and the latch, and clears signal state (§3.3). **`Conceal`** runs the frame upsample-only on the zeroed core input: delay lines continue, E′/Q′ become invalid, D2's k′x rule applies, and the latch is kept. After a concealed frame, HF waits for the next usable header (D2, Errata D7). After `Reset()`, the first df=1 frame takes the sticky D10 fallback; HF resumes at the next usable header (Errata L1: recovery depends on usable headers). An sfIndex/chCfg change does a full reset. | |
| D12 | Code goes in `src/Aibell.Audio.Aac/Sbr/` (later `Ps/`), namespace `Aibell.Audio.Aac`, all `internal`. The exceptions are the values that appear on the public `AacDecoder`: `AacOutputFormat`, `SbrHandling`, `SbrOutputMode` and `SbrSignalling` are `public` (otherwise CS0053). | |
| D13 | 960-sample framing stays refused (AudioSpecificConfig.cs:23-24; user decision). `numTimeSlots` stays a parameter; 15 is exercised only by pure grid unit tests (the [0,8,15] case and Errata C6 Table 9 row 1); end-to-end decoding is tested only with 16. **Code the 1024-derived constants as expressions in l_f = RATE·numTimeSlots now** (X_Low rows l_f+tHFGen, "slots 8..39 from W" → 8..l_f+7, the Y′ tail l_f+tHFAdj … l_f+tHFAdj+5, the covariance upper limit l_f+6, lTemp = RATE·t′E(L′E) − l_f, the 32-slot X/synthesis loop, frame length 2N), so 960 is not a rewrite later. | **Future note (Errata D13, Table 4, L1, Annex A):** at N = 960, l_f = 30 (8.A.3 p1165; Errata C6/C9). Table 4: dual-rate 960 24/48 kHz → 48 kHz, 1920 samples; downsampled 960 48/96 kHz → 48 kHz, 960. L1 preroll 960/1920/3840. PS stays on a 32-slot grid (Errata D13; §7 seam 4): fixed endpoints [7,15,23,31] instead of ISO's [6,14,21,29], a held region through 31, SBR analysis/synthesis still 30 slots, PS history advances by 32. Annex A case: "24 kHz, 960 frame. Dual-rate SBR with a valid four-envelope PS header" → "48 kHz, two channels, 1920 samples, preroll 3840. The PS parser reports endpoints 7, 15, 23 and 31." How the two extra PS positions get input is open for then. |
| D14 | **goalSb = NINT(2.048e6/FsSBR)** (Fig 4.48 p726; spec.txt 49965 says only "Fs"), confirmed by errata §6.2 (Table 7 example: goal border 64 at FsSBR 32 kHz). | With the core rate, goalSb > 64 always and the branch would be dead code. The S3 Table 7 unit test pins it. |
| D15 | **Output channels follow Errata C1 / Table 3 from v1** (user decision). For an eligible single SCE (chCfg 1) with SBR active and PS not explicitly off (leading AOT 5; tail flag 1 without a PS flag; implicit SBR from an LC lead), OutputChannels = 2. The same QMF X feeds **two `QmfSynthesis64` instances** (not a PCM copy), so L == R until PS starts and the right bank's state is warm when it does (Errata C1 "send the same QMF input through the two synthesis paths"). Explicit PS-off (tail 0x548 with psPresentFlag = 0) keeps 1 channel; every id-2 payload is skipped and counted (`PsIgnoredPayloads`). Leading AOT 29 or psPresentFlag = 1 gives 2 channels. A configured two-channel or multichannel core never acquires PS (id 2 skipped, counted). LC without SBR, sbrPresentFlag = 0, and an equal-rate tail with no first-block payload stay at the core channel count. The channel count is decided at commit together with the rate and never changes when PS activates. | 1.6.6.3 (p70): "decide the number of output channels to be two for a single channel element containing SBR data … If no PS data is found the mono output shall be mapped to the two opened channels"; 1.6.6.4 (p70-71): psPresentFlag = 0 → "employ the original channelConfiguration"; Table 1.26 (p70). Resolves Q3. |
| D16 | **Errata D18 (in-band PCE) is recorded, not implemented in S0-S9.** The LC core only skips PCEs (AacDecoder.cs:182-183 → `SkipProgramConfig` :869). Future LC slice: the first PCE in a raw_data_block may be evaluated as a trial layout update even when a configuration (chCfg ≠ 0 / ASC) exists; it is adopted only if layout setup succeeds, at most one trial PCE per block, later PCEs in the block only parsed. Needs a full PCE parse; LC stays byte-identical when the PCE matches the existing layout. ISO-distinction counter `PceTrialLayoutUpdates`. Open: whether an adopted layout change counts as a reconfiguration that clears the SBR latch and reopens Errata-D4 detection, and how it changes OutputChannels / C1 eligibility (Q9). | 4.5.1.2 (p530): "An MPEG-4 decoder is always required to parse any program_config_element() inside the AAC payload." |

### 1.2 Errata compatibility

**Policy (user decision):** "There are some gaps between the specification provided and the most common implementations." **Compatibility with the examined decoder takes precedence.** Every Departure is adopted (its **float** numeric path, since this decoder is float), every Clarification is applied, and the Latitude choices are followed. Per errata Table 1 ("preserve the ISO distinction when reporting conformance"), each departure that changes acceptance or output stays visible through a named statistic or a doc note. The clean room still holds: spec + errata + black-box tools only.

| Item | Topic (errata clause, printed page) | Plan handling | Where |
|---|---|---|---|
| Errata D1 | ASC extension location (§2.2, p4) | **Adopted.** Bit-by-bit search for the first 0x2B7 in a length-bounded ASC; `ExtensionSearchOffsetBits` (inspector note "non-ISO tail location" when > 0). LATM part: future note. | §4.1 step 4; S0 |
| Errata D2 | Same-rate ASC forms (§2.2, p4) | **Adopted.** Equal-rate tail deferred to a first-block payload (`SbrEqualRateTailDeferred`); equal-rate leading AOT 5/29 explicitly downsampled. | §4.2; S2, S9 |
| Errata D3 | Literal core rate (§2.2, p4) | **Adopted** (already the behaviour): index-15 core rate refused, also under AOT 5/29. Doc note vs 4.5.1.1/Table 4.82 (p529). | §4.1 step 3; S0 |
| Errata D4 | Implicit activation (§3.1, p5) | **Adopted.** First-frame lock for ADTS and MP4; later payloads ignored and counted (`SbrIgnoredFills`). | plan D1, plan D2; §4.4; S2 |
| Errata D5 | Rate cap (§3.2, p5) | **Adopted.** No profile ceiling; `SbrOutputAboveLevelCap`. ext < 2·Fc → downsampled, else dual rate; a non-standard ext is never refused (`SbrNonstandardExtensionRate`). | plan D4; §4.2; S2 |
| Errata D6 | SBR CRC (§4.2, p6) | **Adopted.** Field consumed, never gates PCM; `SbrCrcErrors` diagnostic only. | plan D10; S3 |
| Errata D7 | Fallback (§4.2, p6) | **Adopted.** Sticky per-element fallback until the next usable header; rate/length kept. | plan D2, plan D10, plan D11; S4, S5 |
| Errata D8 | Frequency-table domain (§5.1, p7) | **Adopted.** FsSBR = 2·map(core) ∈ 12 discrete rates; anything else fails `UnsupportedInternalRate`. | §4.2; S3 |
| Errata D9 | Patch count (§6.1, p8) | **Adopted.** Six patches accepted, seventh pass → `TooManyPatches`; `SbrSixPatchHeaders` reports the ISO verdict. | S3 |
| Errata D10 | SBR indices (§8, p10) | **Adopted.** Position-dependent differential checks; `SbrIsoRangeDepartures`. | S4 |
| Errata D11 | Gain arithmetic (§10.2, p12) | **Adopted.** Limiter/boost ε0 = 2^-23 (float path); ISO 1e-12 kept as `Eps0Iso` doc constant. | §3.1 constants; S5 |
| Errata D12 | PS cue mode changes (§11.2, p13) | **Adopted (PS phase).** Signalled direction decoded; `PsModeChangeDt`, `PsIpdWithoutIid`. | §7 P1 |
| Errata D13 | Short PS framing (§12.1, p14) | **Deferred** with 960 framing (future note). `PsSlots` = 32 seam now. | plan D13; §7 seam 4 |
| Errata D14 | Initial PS matrix (§13.2, p15) | **Adopted (PS phase).** Fresh instance interpolates from zero. | §7 P2 |
| Errata D15 | Omitted PS data (§13.2, p15) | **Adopted (PS phase).** PS state survives a frame without ps_data; `PsAbsentFrames`. | §7 P2 |
| Errata D16 | Held phase data (§13.2, p15) | **Adopted (PS phase).** Held indices evaluated as a synthetic envelope; `PsHeldPhaseEnvelopes`. | §7 P1/P2 |
| Errata D17 | LATM scope (§14.1, p16) | **Deferred** (LATM out of scope); future note. Non-LATM replacement trigger already matches D2. | §1 Out of scope; plan D2 |
| Errata D18 | In-band PCE (§14.1, p16) | **Deferred**, recorded as plan D16 (future LC slice; `PceTrialLayoutUpdates`). | plan D16; Q9 |
| Errata C1 | Explicit absence and implicit PS (§2.1/§3.1, p4-5; Table 3) | **Applied from v1.** Mono SBR with PS not explicitly off → two equal channels; explicit PS-off → 1 channel, id 2 ignored; sbrPresentFlag 0 → no SBR. | plan D15; §4.2; S2 |
| Errata C2 | SBR extension payloads (§4.1, p6; Table 5) | **Applied.** FIL budget 8·cnt−4 from typeStart+4; extended-data loop; independent CCE is an SBR owner; LFE gets no high band. | §4.3; plan D9; S4, S7; §7 P1 |
| Errata C3 | Header defaults and rebuild triggers (§4.3, p6) | **Applied.** Default values written out; limiter-only rebuild is not a reset. | §3.1 SbrHeader; §3.3; S3 |
| Errata C4 | Frequency tables (§5.1, p7) | **Applied.** Full-rate grid FsSBR/128 also in downsampled mode; master/crossover/HF-extent checks (Table 6). | S3; S9 |
| Errata C5 | Patching and band membership (§6.3, p8) | **Applied.** Source chooses p, destination chooses noise and limiter band; uncovered bins zero. | S5 |
| Errata C6 | Time grids (§7.1, p9; Tables 8/9) | **Applied.** L_E checked before arrays are indexed; non-increasing borders rejected; Table 9 row 1 test. | S4 |
| Errata C7 | Differential decoding (§7.2, p9; Table 9) | **Applied.** Both resolution maps spelled out; Table 9 rows 2-3 tests. | S4 |
| Errata C8 | Stereo coupling and quantisation (§8, p10) | **Applied.** Order, per-channel harmonics, separate level/balance histories, worked dequant example. H1 is **not** resolved by C8. | S4, S7 |
| Errata C9 | QMF timing and overlap (§9.1, p11) | **Applied** (already the plan); crossover-change example test. | S5 |
| Errata C10 | Fallback definition (§9.2, p11) | **Applied.** Crossover 32, empty generated range; QmfSynthesis32 in downsampled mode. | plan D2; S5; S9 |
| Errata C11 | HF adjustment mapping (§10.1, p12) | **Applied.** Three maps, joint E_Curr average, band-wide S_Mapped. | S5 |
| Errata C12 | Smoothing and indices (§10.3, p12) | **Applied.** History rolled at every non-reset boundary; noise/sine index rules. | S5, S6 |
| Errata C13 | PS tail coverage (§12.2, p14) | **Applied (PS phase).** Synthetic envelope at slot 31. | §7 P1/P2 |
| Errata C14 | PS hybrid path (§13.1, p15) | **Applied (PS phase).** 71/91 hybrid bands, no added delay, kmax per grid. | §7 P2 |
| Errata C15 | PS interpolation and grid change (§13.1, p15) | **Applied (PS phase).** First region from endpoint −1; Table 8.47 remap. | §7 P2 |
| Errata C16 | ADTS and LATM signalling (§14.1, p16) | **Applied** for ADTS (known output rate ≠ initialised HF path); LATM part future note. | §4.5; §1 Out of scope |
| Errata L1 | Preroll reporting (§3.3, p5) | **Followed.** `PrerollSamples` 1024 / 2048 / 4096. | §4.2; §4.4 |
| Errata L2 | PS tool coverage (§11.2, p13) | **Followed:** unrestricted PS (34-band, IPD/OPD, Ra/Rb); baseline 8.A.4 documented, not used. | §1; §7 |
| Errata L3 | Legacy DRC (§14.2, p16; Table 13) | **Followed.** DRC parsed, not applied; `DrcFrames`; CHECK test. | §3.2; S2 |
| Errata L4 | SBR representation (§14.2, p16; Table 13) | **Followed.** HQ SBR for every stream. | plan D3 |

---

## 2. Spec map

| Topic | Section | spec.txt lines | Physical pages |
|---|---|---|---|
| AudioSpecificConfig syntax (Table 1.15), `GetAudioObjectType` (Table 1.16) | 1.6.2 | ~3673-3890 | p52-55 |
| `bits_to_decode` | 1.6.3.10 | 4215 | p61 |
| SBR signalling, Tables 1.25/1.26, output-rate options, downsampled SBR mandate | 1.6.5 | 4431-4634 | p64-67 |
| PS signalling, implicit-PS channel rule | 1.6.6 | 4634- | p67-71 |
| Decoder delay | Table 1.27 | | p71 |
| SBR payload syntax | 4.4.2.8, Tables 4.62-4.74 | 35534-36094 | p517-525 |
| SBR semantics, header defaults (Tables 4.105-4.111), CRC, element ordering, CCE/LFE rules | 4.5.2.8 | 40452-40830 | p588-594 |
| Definitions, constants, variables, Table 4.82 FsSBR mapping | 4.6.18.1-2 | 47954-48237 (Table 4.82 at 36349) | p696-700 |
| Frequency band tables (Figs 4.39-4.41) | 4.6.18.3.2 | 48237- | p701-707 |
| Time/frequency grid (Table 4.174) | 4.6.18.3.3 | | p708-709 |
| Envelope and noise delta decoding | 4.6.18.3.4 | | p710-711 |
| Dequantisation | 4.6.18.3.5 | | p712-713 |
| Requirements | 4.6.18.3.6 | -49211 | p713-714 |
| Analysis, synthesis-64, synthesis-32 QMF; no phase shift | 4.6.18.4 (Figs 4.42-4.44) | 49211-49615 | p714-720 |
| Tool overview, X_Low/X assembly, lTemp | 4.6.18.5 (Fig 4.47) | 49615-49830 | p718-724 |
| HF generation, Table 4.175, patches (Fig 4.48) | 4.6.18.6 | 49830-50042 | p724-727 |
| HF adjustment (mapping, E_Curr, gains, limiter, boost, smoothing, assembly; Table 4.176) | 4.6.18.7 | 50042-50498 | p727-733 |
| Low-power SBR (not implemented) | 4.6.18.8 | 50498-51363 | p733-745 |
| Huffman tables 4.A.78-4.A.88, QMF window 4.A.89, noise table 4.A.91 | 4.A.6 | 56756-~58100 | p824-848 |
| Informative encoder (fixture design only) | 4.B.18 | 59523 | p870 |
| ps_data syntax | Tables 8.9-8.14 | ~76571 | p1110-1112 |
| PS decoding | 8.6.4 | 78813 | p1142-1165 |
| SBR+PS combination (8.A.3); baseline 8.A.4 documented, **not** used (Errata L2) | Annex 8.A | 80287 | p1165-1167 |
| PS Huffman tables | 8.B.17-8.B.21 | 81864+ | |
| Program config element (Errata D18, future) | 4.5.1.2 | 36420-36478 | p530 |
| DRC syntax and semantics (Errata L3) | 4.4.2.7, 4.5.2.7.5 | 39986, 40209-40240 | p585 |
| Errata (compatibility reference) | `HE-AAC-Technical-Errata.pdf` | | printed p1-19 |

---

## 3. Architecture

### 3.1 Module layout (`src/Aibell.Audio.Aac/Sbr/`)

Each file's header comment names its subclause and pages.

| File | Spec | Contents |
|---|---|---|
| `SbrTables.g.cs` (generated) | 4.A.79-4.A.89, 4.A.91 | The 10 Huffman tables as `(byte Length, uint Code)[]`, QMF window `c[640]`, noise table `V[512]` (re, im). |
| `SbrConstants.cs` (hand-entered; each array cites its page) | p698-700, p701-702, p725, p730-731 | See the constants list below. **`static readonly` arrays only**, never `ReadOnlySpan<T> x = [...]` for non-byte T (it allocates in Debug). |
| `SbrCodebooks.cs` | 4.A.78 p825 | 10 `HuffmanDecoder`s following the Codebooks.cs:15 pattern. Aliases f_noise_3_0 = f_env_3_0 and f_noise_bal_3_0 = f_env_bal_3_0 (4.A.78 Note 2). Decoding returns `symbol − LAV`. |
| `SbrHeader.cs` | Table 4.63 p518; Tables 4.105-4.111 p589-590 | Value struct. When extra_1/extra_2 = 0, **defaults** are applied, not previous values (Note 3; Errata C3): extra_1 = 0 → bs_freq_scale = 2, bs_alter_scale = 1, bs_noise_bands = 2; extra_2 = 0 → bs_limiter_bands = 2, bs_limiter_gains = 2, bs_interpol_freq = 1, bs_smoothing_mode = 1 (Tables 4.105-4.111, p589-590; same values in `SbrConstants`). `RequiresReset(in prev)` compares the six reset fields. An absent header retains the last **usable** settings (usable = passed table derivation). |
| `SbrCrc.cs` | 4.5.2.8.1 (spec.txt 40763), Fig 4.21 | CRC10, G = x^10+x^9+x^5+x^4+x+1, initial 0, MSB first, over bs_header_flag … bs_fill_bits (the type nibble and the CRC field are outside). **Diagnostic only** (D10, Errata D6): a mismatch increments `SbrCrcErrors` and changes nothing else. |
| `SbrFrequencyTables.cs` | p701-707 | k0, k2, fMaster/NMaster, fTableHigh/Low/Noise, NHigh/NLow/NQ, kx, M, the i(k) maps and the two delta-resolution index maps (S4). `TryBuild(int fsSbr, in SbrHeader, out SbrRequirement failed)` switches on the 12 discrete internal rates (Errata D8) and does not evaluate interval conditions; `BuildLimiter(int limiterBands)` is separate. Comment: "Errata C4: grid is FsSBR/128 even in downsampled mode; only QmfSynthesis32 differs." Doc note: "Errata D8: the frequency-table path accepts only the 12 discrete rates; this is not an ASC/profile acceptance rule." |
| `SbrPatches.cs` | Fig 4.48 p726 | numPatches (≤ 6, Errata D9), patchNumSubbands[6], patchStartSubband[6]. Six entries suffice because the `TooManyPatches` check runs before a seventh pass writes index 6 (S3). patchBorders has 7 entries (Fig 4.41: patchBorders[0..numPatches]); limTable has NLow + 6. Doc note: "ISO 14496-3 4.6.18.3.6 limits numPatches to 5; errata D9 accepts 6 for compatibility; the conformance verdict is reported separately through SbrSixPatchHeaders." |
| `SbrRequirements.cs` | p713-714 | One named predicate per requirement, returning a reason enum. |
| `SbrGrid.cs` | p708-709, Table 4.174, Table 4.176 p728 | frameClass, L_E, L_Q, t_E[6], t_Q[3], r[5], pointer, middleBorder, l_A; `Build()`/`Validate()`. L_E is accepted by the parser before any array is indexed (S4, Errata C6). Every border vector is half-open (start included, stop excluded; p708), and the same convention applies to t_Q when noise floors are mapped onto envelopes (p728). |
| `SbrChannelData.cs` | Tables 4.69-4.74 | Per-channel parsed data in fixed arrays. Per element: coupling, the effective amp_res, extension ranges. |
| `SbrParser.cs` | Tables 4.62, 4.64-4.74 | One static method per syntax table, named after it. Each returns `SbrParseStatus`; uses the soft bounded reader (D8). |
| `SbrEnvelopeDecoder.cs` | p710-711 | Delta decoding with the resolution maps. Stores integers. |
| `SbrDequantizer.cs` | p712-713 | E_Orig/Q_Orig (double), single and coupled. |
| `QmfAnalysis32.cs` | Fig 4.42 p714 | x[320]; fast form via `Aibell.Audio.ComplexFft(64)`, with pack/unpack between SoA and the interleaved FFT in per-instance scratch. |
| `QmfSynthesis64.cs` | Fig 4.43 p715 | v[1280]; `ComplexFft(128)`. |
| `QmfSynthesis32.cs` (S9) | Fig 4.44 p716 | v[640]; `ComplexFft(64)`. |
| `HfGenerator.cs` | p724-726 | Covariance, α0/α1, bwArray, patching. |
| `HfAdjuster.cs` | p727-732 | One method per sub-step. |
| `SbrChannel.cs` | p718-721, Fig 4.47 | Per-channel state (§3.3). `ProduceX(...)` is separate from synthesis (the PS seam). |
| `SbrElement.cs` | 4.5.2.8.2.2 | Per SCE/CPE/independent CCE (D9): current and previous header, headerSeen/hfEnabled (sticky, D2), tables, `SbrChannelData[2]`, last coupling, frameValid, `PsActive` state (§7 P2, Errata D15). |
| `SbrProcessor.cs` | — | Allocated at latch. Maps output channels to elements, runs the pipeline, owns `sbrOut`, handles the upsample-only paths, Reset and Conceal, and the single ×32768 / ÷32768 scale site. |
| `AacOutputFormat.cs` | Tables 1.25/1.26 | `public readonly record struct AacOutputFormat(int CoreRate, int OutputRate, int OutputFrameLength, int OutputChannels, int PrerollSamples, SbrOutputMode Mode)` with `SbrOutputMode { None, DualRate, Downsampled }`, and `static Resolve(AudioSpecificConfig?, bool sbrSeenInFirstBlock, int coreChannels)` (Ps is read from the ASC as `bool?`; chCfg 0 is refused, so `coreChannels == 1` means a single SCE). The only place D1/D4/D15 and Errata L1 live. |

**Constants in `SbrConstants.cs`:**
- ε=1; NOISE_FLOOR_OFFSET=6; RATE=2; panOffset={24,12}; tHFGen=8; tHFAdj=2; εInv=1e-6;
- **ε0 = 1.1920929e-7** (= 2^-23, single-precision machine epsilon; the float numeric path of the examined decoder, Errata D11). ISO prints ε0 = 10^-12 (p730, for both limiter and boost); that value is kept only as a documented constant `Eps0Iso` for the conformance note and a test. **Do not use C# `float.Epsilon`** (the smallest denormal, 1.4e-45); write the literal 1.1920929e-7 (or `MathF.BitIncrement(1f) - 1f`). The same ε0 is used in both the G_MaxTemp and the G_BoostTemp numerator/denominator. ε (=1, the (1+C) term) and εInv are unchanged by Errata D11;
- header defaults (Errata C3): freq_scale 2, alter_scale 1, noise_bands 2, limiter_bands 2, limiter_gains 2, interpol_freq 1, smoothing_mode 1;
- limGain = {0.70795, 1.0, 1.41254, 1e10} (p730); GBoostMax = 1.584893192; GMax cap = 1e5;
- hSmooth[5] (p731); φ sin re/im; newBw Table 4.175 (p725); limiter bands-per-octave {1.2, 2, 3};
- the Table 4.82 FsSBR mapping and the 12 Errata D8 internal rates {16000, 22050, 24000, 32000, 44100, 48000, 64000, 88200, 96000, 128000, 176400, 192000}; startMin/stopMin and the 6 offset rows (p701-702); LAVs.

**Test-only, in `tests/Aibell.Audio.Aac.Tests/Sbr/`:**
- `QmfReference.cs`: Figs 4.42-4.44 verbatim in double, O(N²).
- `SbrStreamWriter.cs`: an SBR bit writer on `SyntheticStream.cs`.
- `SbrInjector.cs`: splices FIL(EXT_SBR) after the SCE/CPE of real LC ADTS frames and rewrites the ADTS length. For mono and stereo, END is the last three 1-bits before the alignment, so no decoder hook is needed. An `internal AacDecoder.ElementEnds` debug hook is added only for 5.1/7.1 (S7).
- `OracleHarness.cs`: runs ffmpeg `aac` / `aac_fixed` / gst `faad`, then aligns and computes metrics (§6).

**Precision**
- QMF banks, X_Low/X_High/Y/X and the output are **float SoA**: separate re[]/im[] arrays, flat `[slot*64+band]`.
- Covariance, α, bwArray, E_Orig/Q_Orig, E_Curr, gains, limiter, boost and smoothing are **double**. E_Orig can exceed 2^69 (p712), and the α rules use exact zero tests.
- G_Filt and Q_Filt are cast to float only when applied.
- `ComplexFft` is float throughout (twiddles `float[]`, ComplexFft.cs:20) and interleaved (:48). The fast banks are float-only; double accuracy is checked only in the reference.
- The SBR code uses `Aibell.Audio.ComplexFft` fully qualified (Aac's `Imdct` at Transforms.cs:54 shadows Core's).

### 3.2 Per-frame data flow after latch

```
Decode(core AOT, sfIndex, chCfg, payload)
 ├─ element loop: FIL 13/14 → SbrSignaled=true, sawSbrFill=true (owner required for sawSbrFill, Errata D4)
 │     owner = preceding SCE (non-LFE), CPE or independent CCE (D9) → SbrParser (soft bounded reader) → SbrElement
 │     first SBR FIL of the first completed block with implicit signalling → latch + allocate, then parse
 ├─ FinishChannels(); :198 channel guard; :199-200 zero-fill missing channels
 └─ if SbrActive: SbrProcessor.Process(output, max(decodedChannels, roles.Length))
     every core channel (incl. LFE, non-SBR, missing/zeroed): QmfAnalysis32 (×32768) → W
       X_Low slots 0..7 = W′ masked by k′x; slots 8..39 = W masked by kx (all 32 when upsample-only)
     each valid element: header reset? rebuild tables/limiter; envelope decode + dequant;
       per channel: HfGenerator (X_Low→X_High), HfAdjuster (X_High→Y)
     per channel: ProduceX → X[32][64]   (upsample-only: X=X_Low(k,l+2), k<32; set k′x=32, M′=0, lTemp=0)
     ── PS hook (later): mono X + X_Low slots 34..39 (k<5) → X_L, X_R
     ── DRC hook. Errata L3: legacy DRC is parsed and not applied (examined behaviour); optional ISO
        application would be QMF-domain, delayed to match MDCT→QMF synthesis, after PS (4.5.2.7.5 p585; 8.A.3 p1166)
     per OUTPUT channel: QmfSynthesis64 ×32 → sbrOut[oc][2048] (÷32768 folded into 1/64)
       output channel oc → (element, X source); dual mono (D15): both outputs read element 0's X,
       each with its own bank (no PCM copy); with PS: PS X_L / X_R
     independent CCE (D9): its own analysis → HF → synthesis, then += factor·cceSbrTime into its targets
     roll state (§3.3)
```

- `Process` runs after :198-200 so that a frame rejected by the channel guard does not advance SBR state. Missing channels still run upsample-only on their zeroed input, so `GetChannel` never returns stale data.
- Analysis runs on every channel every frame, so W′ is always continuous. LFE and non-SBR channels use the same QMF pair and keep the same delay (4.5.2.8.2.2: "delayed and resampled"; Errata C2 Table 5: keep the AAC-derived content, no SBR high band).

### 3.3 Inter-frame state (preallocated at latch)

| State | Owner | Spec | Initial / `Reset()` | On header reset=1 |
|---|---|---|---|---|
| headerSeen, last valid header, tables, patches, limiter | SbrElement | spec.txt 40768; p700 | false; **kept** by Reset; cleared by sfIndex/chCfg change; set false by any plan-D2 / Errata-D7 fallback until the next usable header | reset=1 (six fields) → rebuild everything plus the reset actions in this table. **A bs_limiter_bands change with reset=0 → only `BuildLimiter` on the existing tables/patches; not a reset** (G_Temp/Q_Temp not refilled, indexNoise not zeroed, E′/Q′ stay valid; Errata C3). limiter_gains, interpol_freq, smoothing_mode and amp_res changes take effect immediately with no rebuild. |
| Analysis x[320] | SbrChannel | Fig 4.42 | 0 | kept |
| Synthesis v[1280] (S9: 640) | per output channel (two for dual mono, D15) | Figs 4.43/4.44 | 0 | kept |
| W′ (last 8 slots × 32), k′x | SbrChannel | p719-720 | 0, k′x=0 at true start; **32 after any upsample-only frame** | kept |
| Y′ tail = previous Y slots **34..39** for k′x ≤ k < k′x+M′; k′x, M′, bsco′ (always 0); t′E(L′E) → lTemp | SbrChannel | p719-721 | 0, lTemp=0; upsample-only frames set M′=0, lTemp=0 | kept |
| E′ (ints, last envelope), r′, L′E, coupling and table sizes, valid flag. In coupled mode ch0 holds the **level** indices and ch1 the δ-scaled (×2) **balance** indices, as integers before dequantization; level and balance never cross-predict, and dequantized L/R values are never stored as history (Errata C8) | SbrChannel | p710-711 | invalid | invalid if NLow/NHigh change |
| Q′ (ints), L′Q, valid flag | SbrChannel | p711 | invalid | invalid if NQ changes |
| bwArray′[5], invf′[5] | SbrChannel | p725 | 0 | kept by index |
| l′A, L′E → lAPrev | SbrChannel | p727-729 | **l′A = L′E = 0** ("assumed to be zero for the first SBR frame", spec.txt 50051), so lAPrev = 0 | — |
| S′IndexMapped[64], per absolute subband | SbrChannel | p728 (spec.txt 50135) | 0 | **kept**; entries outside the previous [k′x, k′x+M′) read as 0 |
| G_Temp/Q_Temp history (4 columns per band, **relative to RATE·t_E(0)**), primed flag. **Rolled at every non-reset frame boundary, including frames decoded with smoothing_mode = 1** (always written at the fixed 4-column offset regardless of h_SL; Errata C12) | SbrChannel | p731-732 | refill on first frame | refilled from G_LimBoost(m,0)/Q_MLimBoost(m,0) |
| indexNoise | SbrChannel | p732 | 0 | **0** |
| indexSine | SbrChannel | p732 | 0 | **not cleared** |
| amp_res working copy | per frame | Table 4.69 | reloaded from the header every frame | — |
| last coupling | SbrElement | | — | a switch invalidates E′/Q′ (plan-owned policy, ISO- and errata-silent; still subject to the S7 H3 probe) |
| SbrActive, output format | decoder | | **kept** by Reset and Conceal; replaced only by `ConfigureOutput` or an sfIndex/chCfg change | — |

**Buffers per channel, reused every frame:**
- X_Low 40×32 complex;
- X_High 40×64 complex, zeroed per frame (required: when the final patch is discarded, bins [patchBorders[numPatches], kx+M) get no generated signal and must be zero before HF adjustment, Errata C5);
- **Y double-buffered** (current/previous 40×64 complex), so the Y′ tail survives the per-frame clear;
- X 32×64 complex;
- G_Temp/Q_Temp (4+40)×64 double each;
- E_OrigMapped, Q_Mapped, S_IndexMapped, S_Mapped and E_Curr as 5×64 double.

That is about **145 KB per channel** (about 125 KB before Y double-buffering), about 1.2 MB for 7.1, allocated only at latch. Each independent CCE with SBR (D9) adds about 145 KB, and dual mono (D15) adds one extra synthesis bank (v[1280] floats, about 5 KB) per mono SBR stream.

---

## 4. Signalling and output-format changes, per container path

### 4.1 `AudioSpecificConfig.cs` (:7-44): Table 1.15 literally (p52-54)

1. Read `GetAudioObjectType` (escape 31 → 32 + 6 bits), sfIndex and chCfg.
2. If AOT is 5 or 29: Sbr = Present (and Ps = Present for 29). Read extSfIndex (escape 15 → a 24-bit rate), then the **core** AOT. A core AOT other than 1 or 2 → unsupported.
3. Read GASpecificConfig. Keep rejecting 960 (:23-24), dependsOnCoreCoder and chCfg 0 (:22), and keep rejecting an explicit core 24-bit rate (:17). The rejection also applies to the core index of a leading AOT 5/29 ASC; only extensionSamplingFrequencyIndex may use escape 15. Doc note: "Errata D3 departure: ISO 4.5.1.1/Table 4.82 (p529) would map a literal rate to nominal tables; refused for compatibility even when the literal equals an indexed rate."
4. **Tail search (Errata D1 departure).** Only for an eligible configuration: an AAC-LC/Main lead (not a leading AOT 5/29) whose ASC length is known (MP4 esds DecoderSpecificInfo length = `bits_to_decode()`, 1.6.3.10 p61; the parser takes `Parse(data, int? bitLength)` and does no tail search without a length). After GASpecificConfig, **search bit by bit for the first 0x2B7 while ≥ 16 bits remain (the ISO position, Table 1.15 p54-55, is offset 0)**:
   ```
   while BitsLeft >= 16 {
     if Peek(11) == 0x2B7 { Skip(11); parse the extension; break } else Skip(1)
   }
   ```
   - extension: read the ext AOT; if it is 5, read sbrPresentFlag; if that is 1, read extSfIndex (+ 24-bit escape), then, **nested and literal/positional**, if ≥ 12 bits remain read 11 bits and, if they are 0x548, psPresentFlag (the errata searches only for the SBR marker);
   - stop at the **first** 0x2B7 match. A match whose ext AOT is neither 5 nor 22 ends the search with no extension; extension AOT 22 → unsupported (plan choice; errata silent);
   - record `ExtensionSearchOffsetBits` (bits skipped before the marker). When it is > 0 the inspector notes "non-ISO tail location".

This replaces the misplaced 0x548 check (:31) and the throws at :19 and :28-33. The record gains `CoreObjectType`, `Sbr` and `Ps` (`bool?`, null = implicit), `ExtensionSamplingIndex`/`ExtensionSamplingRate`, `ExtensionSearchOffsetBits`, a `LeadingSbrAot` flag (AOT 5/29 form vs tail form, needed by Errata D2) and `OutputSampleRate`.

**Existing vectors that change outcome** (Mp4AacTests.cs:183-190, rebuilt deliberately in S0):
- `{0x12,0x10,0x56,0xe5,0x80}` now parses as LC 44.1 kHz + 0x2B7, AOT 5, sbrPresentFlag=1, ext index 0 (96 kHz) → `Resolve` gives DualRate 88200 Hz (96000 ≥ 2·44100, Errata D5), counted in `SbrNonstandardExtensionRate`; no longer refused.
- `{0x2a,0x10}` is AOT 5 with only 3 bits left for extSfIndex → `AacException` → `InvalidDataException` ("damaged").

### 4.2 `AacOutputFormat.Resolve`

No profile-level ceiling applies to any row (plan D4, Errata D5); Fo > 48 kHz sets `SbrOutputAboveLevelCap`.

| Signalling | Result | OutputChannels (mono core) | PrerollSamples |
|---|---|---|---|
| Explicit leading AOT 5, ext = 2·core | DualRate, 2·core | 2 (C1: PS undeclared) | 4096 |
| Explicit leading AOT 29, ext = 2·core | DualRate, 2·core | 2 | 4096 |
| Explicit leading AOT 5/29, **ext = core** | Downsampled from the first frame (S9); upsample-only/QMF fallback until the first header; stays SBR-active even if the first block is AAC-only (Errata D2) | 2 | 2048 |
| Tail 0x2B7, sbrPresentFlag=1, ext = 2·core, no 0x548 | DualRate, 2·core | 2 | 4096 |
| Tail 0x2B7 + 0x548, psPresentFlag=1 | DualRate, 2·core | 2 | 4096 |
| Tail 0x2B7 + 0x548, psPresentFlag=0 | DualRate, 2·core; id-2 payloads ignored and counted | 1 | 4096 |
| **Tail 0x2B7, sbrPresentFlag=1, ext = core (Errata D2 departure)** | **Not explicit.** Treated as undeclared (implicit, Errata-D4 first-frame rule) with ext = Fc remembered. First completed block carries an eligible SBR payload → Downsampled (Fo = Fc, 1024). Otherwise → None (LC), later fills ignored and counted. `SbrEqualRateTailDeferred` counts the deferral (ISO 1.6.5.4 p67 says 2.B with flag 1 "shall operate the SBR Tool") | SBR in block 0 → 2 (1 if 0x548 ps = 0); else 1 | 2048 / 1024 |
| Explicit, ext ∉ {core, 2·core} | ext < 2·core → Downsampled (Fo = core, S9); ext > 2·core → DualRate (Fo = 2·core); `SbrNonstandardExtensionRate` +1 (Errata D5) | 2 for a mono core with PS not explicitly off | 2048 / 4096 |
| 0x2B7 with sbrPresentFlag=0 | None; SBR fills ignored and counted (`SbrIgnoredFills`); no C1 reservation | 1 | 1024 |
| Implicit (LC ASC, ADTS, TS 0x0F), SBR in the first completed block | DualRate, 2·core (any core rate; an unset ext defaults to 2Fc) | 2 | 4096 |
| Implicit, SBR first seen in block 1+ | None, counted (`SbrIgnoredFills`, Errata D4) | 1 | 1024 |
| Implicit, no SBR seen | None | 1 | 1024 |

- **Until S9 lands**, a Downsampled result raises `AacUnsupportedException` in `Decode` mode and is counted (`SbrDownsampledFrames` stays 0); the S2 Errata D2 tests are format-level only. `CoreOnly`/`Reject` are unaffected, so every slice leaves main working.
- A stereo or multichannel core (`coreChannels` ≥ 2) always keeps the core channel count; id 2 is ignored and counted (D15).
- **Errata Table 4** (pinned by a table-driven test): AAC-LC alone N 1024, Fc 24 kHz, Fo 24 kHz, 1024 PCM samples; dual-rate SBR N 1024, Fc/Fg 24/48 kHz, Fo 48 kHz, 2048; downsampled SBR N 1024, Fc/Fg 48/96 kHz, Fo 48 kHz, 1024. The 960 rows are a D13 future note.
- **PrerollSamples** (Errata L1, an interface convention; ISO only gives the CTS delays of Table 1.27, p71: 962 dual-rate, 481 downsampled): one core frame for LC and two output frames when SBR is active. It is a seek hint; recovery still depends on receiving usable SBR/PS headers (§6.4).
- `FsSBR` for the tables is **FsSBR = 2 × map(core)**, where map is Table 4.82 (p529) applied to the **core** rate first (FsSBR definition, 4.6.18.2, p699: "twice the sampling frequency of the core coder (after sampling frequency mapping, Table 4.82)"). The result is always one of the 12 discrete internal rates of Errata D8 (§3.1 constants), also in downsampled mode (Errata C4). Example: core 7350 → map 8000 → FsSBR 16000 (output still 14700); core 64000 → FsSBR 128000, not 96000. `SbrProcessor` passes this value to `TryBuild`.
- The channel count is decided at commit with the rate and never changes later (D15). Errata C16: a known output rate (format committed by an explicit ASC or the first-frame lock) is separate from an initialised HF path (first usable header seen, `SbrFramesBeforeFirstHeader`).

### 4.3 `AacDecoder.cs`

- **:71** `RejectSbr` → `SbrHandling` (D5). `SbrSignaled` stays.
- **:76** `SampleRate` stays core. Add:
  - `OutputSampleRate`, `OutputFrameLength`, `OutputChannels`, `SbrActive`, `Format`;
  - `SbrSignalling { Auto, Present, Absent }`, set from the ASC by MP4; ADTS uses Auto;
  - `ConfigureOutput(AacOutputFormat)`, which **overrides any internal latch**. An unconfigured decoder in `Auto` latches by D1.
- **:93 `GetChannel`** and **:222-271 `MixToStereo`** read through one selector (`sbrOut` when latched, else `output`) and loop to `OutputFrameLength` over `OutputChannels`. The :224 minimum becomes `2*OutputFrameLength`.
- **:134-138** guard unchanged: callers pass the core AOT (1/2).
- **:139-144** an sfIndex/chCfg change clears the latch and does `sbr.Reset(full: true)`.
- **:155-193 element loop:** track `sbrOwner = (id, firstChannel)`. It is set by SCE (non-LFE), CPE and an independent CCE (D9), and cleared by LFE, dependent CCE, DSE, PCE and after a FIL. A FIL(EXT_SBR) directly after an LFE is therefore skipped and counted in `SbrIgnoredFills`, so no high band is ever synthesized for an LFE (Errata C2 Table 5). PCEs are still only skipped (Errata D18 recorded as D16). Pass `payload` and the owner to `ReadFill`.
- **:883-896 `ReadFill`:**
  - keep the count logic;
  - for type 13 (EXT_SBR_DATA) / 14 (EXT_SBR_DATA_CRC) with an owner: set `SbrSignaled` and `sawSbrFill`. An ownerless type 13/14 fill (no preceding SCE/CPE/independent CCE, or after an LFE/dependent CCE/DSE/PCE/FIL) sets `SbrSignaled` but does **not** set `sawSbrFill` and does not latch implicit SBR (Errata D4 "associated", Errata D2 "eligible", Table 5; 4.5.2.8.2.2 p593: the payload is associated with the preceding SCE/CPE). It is skipped and counted (`SbrIgnoredFills`). A black-box probe (an ownerless type-13 FIL in LC ADTS frame 0 → does ffmpeg output 2× rate?) confirms this; if the probe disagrees, record it and flip (S2 and S8 `FillFrame` tests together). Whether a header must be valid ("usable" in Annex A) is also unstated; the plan latches on any associated payload and relies on the plan-D2 / Errata-D7 fallback, consistent with Errata D2's wording;
  - in `Decode` mode with an owner: latch if needed, then parse on `BitReader(payload, typeStart+4, typeStart+8*cnt, soft:true)`, where `typeStart` is the bit position of the 4-bit extension_type nibble. The SBR reader covers [typeStart+4, typeStart+8·cnt), i.e. 8B−4 bits for a FIL with B bytes, because the count includes the type nibble (Errata C2; Table 4.62 p517). The status feeds D10;
  - type 11 (EXT_DYNAMIC_RANGE): parsed/skipped by its count as today, never applied (Errata L3); counted in `DrcFrames`;
  - after an SBR payload, skip the rest of `cnt` (one FIL holds only SBR, spec.txt 36750);
  - `CoreOnly` = detect and skip; `Reject` throws as today (:893).
- **Commit rule:** evaluated during the first block after (re)configuration **whose element loop completes**. `SbrActive = explicit ?? sawSbrFill`, subject to `Resolve` (an equal-rate tail counts as not explicit, Errata D2). Only this block can activate implicit SBR (Errata D4). A throwing block or a `Conceal` before it does not commit.
- **:197-201** `Process` runs after the :198 guard and the :199-200 fill (§3.2). Return `OutputFrameLength`.
- **:205 `Reset()`, :211 `Conceal()`** follow D11. Also reset `CouplingElement.Bank` (CouplingElement.cs:31), an existing nit.
- **`BitReader.cs`:** add the bounded/soft constructor, `EndBit`, `Overrun`, and `BitsLeft = endBit − position`.
- **`AacStatistics.cs`:**
  - `SbrFrames`, `SbrHeaders`, `SbrResets`, `SbrFrameClass[4]`, `SbrCoupledFrames`, `SbrUncoupledCpeFrames`, `SbrSinusoidFrames`;
  - `SbrInterpolFreqOffFrames`, `SbrSmoothingFrames`, `SbrLimiterBands[4]`, `SbrCrcFrames`, `SbrCrcErrors` (diagnostic only, Errata D6);
  - `SbrInvalidFrames[reason]` (reasons include `InvalidGrid`, `AwaitingHeader`, `UnsupportedInternalRate`, `TooManyPatches`, `MasterBandsNotPositive`, `RangeCheck`, `EnvelopeRange` (Errata D10, no ISO counterpart)), `SbrUpsampleOnlyFrames`, `SbrHfDisabledFrames` (Errata D7), `SbrIgnoredFills`, `SbrCceElements` (plan D9), `SbrBorderMismatch`, `SbrDownsampledFrames`, `SbrDfZeroFrames`, `SbrFramesBeforeFirstHeader` (Errata C16);
  - **ISO-distinction counters (errata Table 1):** `SbrEqualRateTailDeferred` (Errata D2), `SbrOutputAboveLevelCap` (Errata D5; also a format flag), `SbrNonstandardExtensionRate` (Errata D5: explicit ext ∉ {core, 2·core}, output Fc or 2·Fc instead of the signalled rate), `SbrSixPatchHeaders` (Errata D9), `SbrIsoRangeDepartures` (Errata D10); the format exposes `ExtensionSearchOffsetBits` (Errata D1);
  - `DrcFrames` (Errata L3); `PsIgnoredPayloads` (Errata C1) and `PsFrames` (always 0 in v1; Errata B.1 dual-mono vs active-PS check), both needed in v1;
  - future LC: `PceTrialLayoutUpdates` (Errata D18, plan D16);
  - later (PS): `PsIidModes`, `PsIccModes`, `PsIpdOpdFrames`, `PsActive`/`PsActivations` (Errata D14/D15), `PsAbsentFrames` (Errata D15), `PsModeChangeDt` and `PsIpdWithoutIid` (Errata D12), `PsStartupRuleBypass` (8.6.5.1 vs Errata D15), `PsEqualBorders` and `PsInvalidFrames[reason]` (decreasing border, reserved mode, range error, overrun), `PsHeldPhaseEnvelopes` (Errata D16), `PsSyntheticTailEnvelopes` (Errata C13), `PsGridChanges` (Errata C15), `PsGrid34Frames`, `PsRbFrames` (Errata L2).

### 4.4 MP4 (`Mp4AacTrack.cs`, `Mp4AacDecoder.cs`)

**`Mp4AacTrack` (:173-176, :182-209):**
- keep the raw stts ticks, the timescales and the raw edit list;
- add `Bind(AacOutputFormat)`, which recomputes timing at the output rate with `timeline = count·OutputFrameLength`;
- count (do not throw on) a mismatch of `sttsDelta·OutputRate/timescale ≈ OutputFrameLength`;
- never hard-code the SBR delay into the edit list.

**`Mp4AacDecoder`:**
- `internal static Open(Stream, SbrHandling)`; the public `Open` uses the default.
- An explicit ASC configures immediately.
- Implicit (and an equal-rate tail, Errata D2): decode packets in `CoreOnly` from packet 0 until the first one whose element loop completes (normally packet 0; a throwing packet does not lock, and a failed decode produces no frame). Latch iff that block's `sawSbrFill` is set, using the same ownership rule as §4.3 (an ownerless fill does not latch, Errata D4). Then `Resolve` → `ConfigureOutput` → `track.Bind` → `Seek(0)`. Payloads first seen in packet 1+ are ignored for this configuration and counted (`SbrIgnoredFills`). The configured format survives `Reset()`.
- `block` (:46) sized `2048·channels`; `SampleRate` (:49) → `Format.OutputRate`; `Channels` (:51) → `Format.OutputChannels`; `LoadNextPacket` (:131) passes `config.CoreObjectType`; :146-149 and `Seek` (:84-105) use `OutputFrameLength`.
- **Pre-roll is 2 packets when `SbrActive`**: decode index−2 and index−1, discard both. LC keeps 1. This matches Errata L1 ("one core frame of preroll for AAC-LC and two output frames when SBR is active"), exposed as `Format.PrerollSamples` (LC 1024; downsampled 2048; dual rate 4096) and printed by the inspector.
- `Channels` = `Format.OutputChannels`; WaveOrder for chCfg 1 + SBR with PS not explicitly off = [0,1] (D15); `MixToStereo` passes 2 output channels through; the :198 guard still checks core channels.
- Update the class doc (:8-9) and the `Open` doc (:56-57).

### 4.5 ADTS and MPEG-TS/HLS (`AdtsFrameReader`, `TransportStreamDemuxer`, `AacPcmSource`)

- `AdtsHeader`/`TransportStreamDemuxer`: no change. ADTS is always implicit (1.6.5.1.2 b): the decision comes from the raw payload at startup (D1 commit rule). LATM (0x11, :214) stays refused (future notes in §1).
- **Errata C16:** "a known output rate" (format committed by an explicit ASC or the first-frame lock) is separate from "an initialised HF path" (first usable SBR header seen; `SbrFramesBeforeFirstHeader`). Container metadata (ADTS profile, esds AOT, ffprobe) is never used to infer the first header-dependent frame (R15).
- **`AacPcmSource.cs`:**
  - `internal TryOpen(..., SbrHandling)`.
  - `frame` (:25) becomes `2*2048`; delete the unused `converted` (:26).
  - `Prime` (:92-108): no re-feed; block 0 already comes out at 2× (D1).
  - `Output` (:178-182) uses `decoder.OutputSampleRate`.
  - `Deliver` (:193-198): `Push(frame, decoder.OutputFrameLength)`, and **resampler capacity `(PrimeFrames+1)*4*decoder.OutputFrameLength`** (:195). Prime can push 3 frames × up to 4 raw blocks × 2048 = 24576 > 16384, and `StereoResampler.Push` throws `InvalidOperationException` when full (StereoResampler.cs:72).
  - File seek (:269-285): `first = Math.Max(0, target − (decoder.SbrActive ? 2 : 1))`, `ResetAfterSeek(target − first)`. Changing only the discard count would drop the target frame itself. `BuildIndex` (:317-337) and network seek (:286-303) stay core-based (D6).
  - `Conceal(Math.Max(1, decoder.Channels))` at :164/:168 is unchanged.
  - Pre-existing and out of scope, noted only: discardFrames counts raw blocks while the index counts ADTS frames (RawBlocks>1).
  - Docs: class doc :6-8, :54, the :94 comment.
- `ManagedPcmSource.cs` :36-38: no change; the format is final after `Open`.

### 4.6 Inspector and consumers

- `AacStreamInspector.cs`:
  - :96 uses `CoreOnly`.
  - In S8: :17 `IsDecodable` drops `Sbr == false`; :23-24 prints "HE-AAC (SBR), core X → Y Hz, 2 ch (mono SBR, PS reserved)" when D15 reserves stereo, "PS off (explicit)" when psPresentFlag = 0, "non-ISO tail location" when `ExtensionSearchOffsetBits` > 0, and the preroll; :166 reports the output rate and channels via `Resolve`.
- Flipped in S8:
  - HlsPlaylist.cs:165-171 `CodecRank` (Q5);
  - RadioFormatNotice.cs:14;
  - curated-stations.json: 24 `"unsupportedFormat": "HE-AAC"` entries, first at :24; re-validate each with RadioCheck;
  - README.md:135/:138;
  - AudioSourceFactory.cs:77 comment;
  - RadioCheck.cs:162 comment;
  - ICuratedStationCatalog.cs:10.

---

## 5. Work slices (one branch each)

Every slice builds, passes all tests and leaves main working. Order: S0-S7, S9, then S8 (S8 flips the default and depends on S9's equal-rate path).

**Repo routine before each commit:**
- `CI=true ./make.sh build`
- `./make.sh format --verify-no-changes`
- `./make.sh test` (background)
- `./make.sh secrets`
- `./make.sh coverage` for the larger slices

Merge after green CI. Existing LC tests stay green with **no tolerance changes**; the LC path is Mode None and byte-identical.

### S0 `feat/sbr-asc-signaling`: ASC parsing

- **What:** §4.1. `Mp4AacDecoder.Open` still refuses SBR with today's message.
- **Files:** AudioSpecificConfig.cs, Mp4AacTests.cs, AudioSpecificConfigTests.cs.
- **Spec:** p52-56, p64-67.
- **Tests** (`AacTestData.Pack`):
  - plain LC; AOT 5 (core 2, extSFI 3, core sfIndex 6); ext index 15 with a 24-bit rate; AOT 29; AOT 31 escape;
  - 2.B with flag 0 and 1; 2.B + 0x548 with PS 0 and 1;
  - guards: 15 bits left → tail not read; 11 bits after extSFI → no PS read; no bit length given → no tail search;
  - **Errata D1 / Annex A row "Tail SBR marker begins after three additional zero bits":** errata input "24 kHz mono. Tail SBR marker begins after three additional zero bits. Tail explicitly disables PS."; expected "48 kHz mono, 2048 samples." Parse level: Sbr=Present, ext rate 48000, Ps=false, `ExtensionSearchOffsetBits` = 3. Decode level (S2 or later): OutputRate 48000, OutputChannels 1, OutputFrameLength 2048. Vector (our derivation: AOT2, sf 6, ch 1, GA 000, 3 zero bits, 0x2B7, AOT 5, flag 1, extSf 3, 0x548, ps 0) `{0x13,0x08,0x0A,0xDC,0xB3,0xA9,0x00}`; the literal ISO parse reads 0b00001010110 ≠ 0x2B7 and finds no SBR. Control without padding `{0x13,0x08,0x56,0xE5,0x9D,0x48,0x00}` → same fields, offset 0;
  - garbage bits that never contain 0x2B7 → no extension, plain LC; a first 0x2B7 whose ext AOT is neither 5 nor 22 → no extension;
  - core AOT ≠ 1/2 under AOT 5 → unsupported;
  - **Errata D3 / Annex A row "24 kHz AAC-LC rate given by the 24-bit escape field"** → "Configuration fails before AAC payload decoding": `AudioSpecificConfig.Parse` throws `NotSupportedException` and `Mp4AacDecoder.Open` refuses without decoding any packet. Vector (our derivation: AOT2, sf 15, 24-bit 24000, ch 1, GA 000) `{0x17,0x80,0x2E,0xE0,0x08}`. Leading-AOT-5 variant (core sf 15 with a literal 24000) → also refused;
  - all fields asserted;
  - the two rebuilt vectors from §4.1 (the parse test and the decoder-level outcome are split: the 0x2B7 vector is no longer refused once `Resolve` lands in S2, DualRate 88200 Hz per Errata D5; in S0 `Mp4AacDecoder.Open` still refuses SBR as a whole);
  - the ffmpeg "SBR+21" file (`t_aac_he.m4a`, a local scratch file) is refused cleanly; commit it only if it is small.
- **Done when:** every Table 1.15 path is covered and the existing refusals are unchanged for users.

### S1 `feat/sbr-tables-qmf`: tables, codebooks, constants, QMF banks (not wired)

- **What:** §6.1 generator, `SbrCodebooks`, `SbrConstants`, `QmfAnalysis32`, `QmfSynthesis64`.
- **Spec:** p714-718, p824-848.
- **Analysis** (Fig 4.42):
  1. shift x by 32; x[0..31] = reverse(new 32 samples);
  2. z[n] = x[n]·c[2n]; u[n] = Σ_{j<5} z[n+64j];
  3. W[k] = Σ_n 2u[n]·e^{iπ(k+0.5)(2n−0.5)/64}.
  - Fast form: W[k] = 2·e^{−iπ(k+0.5)/128}·IDFT64(u[n]e^{iπn/64})[k] for k<32, with IDFT = conj(FFT(conj)).
- **Synthesis-64** (Fig 4.43):
  1. shift v by 128;
  2. v[n] = Σ_k Re(X[k]/64·e^{iπ(k+0.5)(2n−255)/128});
  3. g[128n+k] = v[256n+k] and g[128n+64+k] = v[256n+192+k];
  4. w = g·c;
  5. out[k] = Σ_{n<10} w[64n+k].
  - Fast form with a 128-point IDFT.
- No extra phase (4.6.18.4.4); M and N are used exactly.
- Nothing allocates per call.
- **Tests:**
  1. Tables: counts, prefix-free, Kraft = 1, max length ≤ 24 (actual maximum 0x14 = 20); 4.A.79 index 0 → len 0x12, code 0x3FFD6; a decode round trip over every symbol (index LAV → 0); window spot values c[128] = +0.0132718220, c[256] = +0.3611589903, c[384] = −0.3611589903, c[512] = −0.0132718220, plus the sign rule; noise rows 0 and 256; hSmooth sums to 1 within 1e-12; Table 4.175 has 16 entries; a literal-value test for every hand constant.
  2. `QmfReference` vs the fast banks over ≥ 40 slots with state carried: max |err|/rms ≤ 1e-5 (float). There is no double fast-path bar.
  3. An impulse through analysis matches the reference for every k and l.
  4. Bare-bank scale: a band-centre cosine of amplitude 1 gives |W|² = 2048 ±1% (measured 2045.6). For white noise, assert the analytic E|W_k|² = 4σ²Σc[2n]² (= 127.9999 for σ=1) over the all-band mean of ≥ 10k slots, not per band (per-band spread over 380 slots is 116-143).
  5. Upsample-only round trip (X=W for k<32): a sine through analysis→synthesis equals the ideal 2× upsample **delayed by exactly 578 output samples**, |gain−1| ≤ 3e-3 (measured 0.9987-1.0018 over 300 Hz-10 kHz), SNR ≥ 60 dB (measured 71-81).
  6. Zero allocation over 1000 slots.
- **Done when:** the generated tables are verified, the banks match the reference, and the delay is pinned.

### S2 `feat/sbr-output-plumbing`: format, plumbing, upsample-only, test harness

- **What:**
  - all of §4.2-§4.5: `SbrHandling`, the commit rule, `Resolve` (including OutputChannels per D15 and PrerollSamples), `ConfigureOutput`, the soft bounded reader, and `SbrProcessor` with analysis + upsample-only `ProduceX` + synthesis for all channels (including missing and LFE, and two banks for dual mono);
  - Mp4AacDecoder `Channels`/WaveOrder (chCfg 1 + SBR with PS not explicitly off → [0,1]), MixToStereo, the :198 guard (moved here from P1, Errata C1);
  - Mp4 `Bind`, look-ahead and pre-roll; AacPcmSource seek, capacity and rate; MixToStereo; statistics;
  - `ReadFill` recognises the owner and peeks `bs_header_flag` only;
  - the default stays `Reject`;
  - grep checklist of every `SampleRate`/`FrameLength`/`GetChannel`/`MixToStereo` use, listed in the PR.
- **Test tooling delivered here:**
  - `SbrStreamWriter`, pinned to one hand-derived header: FsSBR 44.1k, start 5, stop 9, xover 0, defaults (kx 14, M 33, NHigh 16, NLow 8, NQ 3 from §S3's worked example, hand re-derived);
  - `SbrInjector`;
  - `OracleHarness` with calibration (§6.3);
  - `tests/fixtures/aac-he-synthetic/`, regenerated behind `AIBELL_WRITE_SYNTHETIC=1` (SyntheticFixtures.cs:127-133 pattern), with a bytes-equal test;
  - csproj `<None Include="../fixtures/aac-he*/*">`.
- **Tests:**
  - All existing tests unchanged. LC PCM hashes are identical, with `SbrFrames == 0` and no processor allocated.
  - Commit rule:
    - LC first block → never SBR (a later fill → `SbrIgnoredFills > 0`);
    - type 13 in block 0 → latched, 2×, 2048, **and block 0's header is parsed** (header count 1 after block 0);
    - an ownerless fill (`AacTestData.FillFrame`) does **not** latch: core rate, 1024 samples, `SbrIgnoredFills` > 0 (flip only if the probe says otherwise);
    - a throwing block 0 does not commit;
    - `Reset()` keeps the latch; an sfIndex/chCfg change clears it and re-evaluates the commit rule on the next block (Errata D4/D17);
    - MP4 (implicit) with SBR first in packet 1 or 2 → **not** latched: core rate, core channels, 1024 samples; `SbrIgnoredFills` > 0 (Errata D4).
  - **Errata Annex A, implicit activation (Errata D4):** errata input "24 kHz mono. First block is AAC only. First SBR payload comes in block two." → "Both frames emit 24 kHz, one channel and 1024 samples." Run it for ADTS and implicit MP4.
  - **`FallbackFrameKeepsRateAndHeaderRestoresHf` (Errata Annex A row 1, Errata D4 + D7):** errata input "24 kHz mono. First block contains usable implicit SBR. Second lacks SBR. Third repeats a usable header." → "All three frames emit 48 kHz, two equal channels, and 2048 samples per channel. The middle frame takes the QMF fallback path." Assert `SbrUpsampleOnlyFrames` == 1 and `SbrHfDisabledFrames` == 1 after frame 2, L == R bit-exact on every frame with `PsFrames == 0`, and that block 3 restores HF. Use non-zero SBR excitation for the HF frames (Errata B.1). The HF assertions run from S5 on; S2 checks rate, channels and length. Variant: block 3 carries SBR data **without** a header → it stays on the fallback path (Errata D7: "A headerless payload alone after that reset does not reinitialize the spectrum"), `SbrInvalidFrames[AwaitingHeader]` +1.
  - **Errata C1 / Table 3 cases:**
    - errata input "24 kHz mono. Backward-compatible ASC declares SBR absent. Block nevertheless carries SBR." → "24 kHz mono, 1024 samples." `SbrFrames` == 0, `SbrIgnoredFills` > 0, processor not allocated. ASC (our derivation) `{0x13,0x08,0x56,0xE5,0x00}`;
    - errata input "24 kHz mono. Explicit SBR present and PS absent. The SBR block carries a PS extension." → "48 kHz mono, 2048 samples. The PS payload is ignored." ASC with tail flag 1, extSf 3 and 0x548 ps = 0 (`{0x13,0x08,0x56,0xE5,0x9D,0x48,0x00}`, our derivation) plus a stream whose sbr_extension carries id 2. Assert OutputChannels == 1 and no PS run (`PsFrames` == 0); the id-2 count is asserted in S4, where sbr_data is first parsed;
    - leading AOT 5, mono core → 2 equal channels (Table 3 row "Leading AOT 5");
    - our own case: a CPE (chCfg 2) whose SBR carries an id-2 extension → 2 channels, PS not run (`PsFrames` == 0); id-2 count asserted in S4.
    - Per Errata B.1, every test that distinguishes dual mono from active PS asserts a statistic (`PsActive`/`PsFrames`), never L == R alone.
  - **Errata D2 equal-rate cases** (format level here, via `Resolve`; `Decode` refuses Downsampled until S9 lands; PCM level in S9):
    - errata input "48 kHz mono. Equal-rate SBR in a tail config. AAC-only first block." → "48 kHz mono, 1024 samples. Preroll is 1024." Later SBR fills are ignored and counted in `SbrIgnoredFills`; `SbrEqualRateTailDeferred` == 1;
    - errata input "48 kHz mono. Equal-rate SBR in a tail or leading AOT 5 config. First block contains usable SBR. No explicit PS-off." → "48 kHz with two equal channels and 1024 samples. Preroll is 2048." Run it for both forms. ASC vectors (our derivation): tail `{0x11,0x88,0x56,0xE5,0x98}` (AOT2 sf3 ch1, 0x2B7, AOT5, flag 1, extSf 3, no PS marker); leading `{0x29,0x89,0x88,0x00}` (AOT5 sf3 ch1 extSf3 coreAOT2 GA000);
    - leading AOT 5 equal-rate with an AAC-only first block → stays SBR-active (downsampled, 2 channels, QMF fallback), per Errata D2 "A leading AOT 5 or 29 with equal rates stays explicitly enabled".
  - **Errata D5 / Annex A "48 kHz mono. Implicit SBR with usable header and no explicit output cap."** → "96 kHz, two equal channels, 2048 samples. Checked in both numeric paths." Assert OutputRate 96000, OutputChannels 2, OutputFrameLength 2048, L == R, `SbrOutputAboveLevelCap` set. Oracle: ffmpeg `aac` (float) primary; `aac_fixed` for rate/channels/length only.
  - **Errata C16:** an explicit MP4 whose first packets carry headerless SBR (or none) outputs 2× rate with upsample-only frames until the first header; `SbrFramesBeforeFirstHeader` counts them.
  - **Errata L3 CHECK (Table 13):** "A valid DRC extension that changes gain but leaves every AAC and SBR input field unchanged is expected to leave this decoder's PCM gain unchanged." Inject a FIL type 11 (EXT_DYNAMIC_RANGE) with a non-unity dynamic_range_sign/ctl into an SBR stream and an LC stream; PCM is bit-identical to the same stream without it, no exception, `DrcFrames` > 0.
  - **Core-band continuity across upsample-only → SBR:** headerless frames, then a header frame; the core band is continuous (no 384-sample hole). This is also the Errata C10 acceptance test.
  - `Resolve`: one case per §4.2 row, including OutputChannels and PrerollSamples; Errata D5 non-standard ext: core 24000, ext 32000 → Downsampled 24000 and core 22050, ext 48000 → DualRate 44100, both with `SbrNonstandardExtensionRate` set; and a table-driven test with the **Errata Table 4** rows exactly (§4.2).
  - **Scale-site test:** a ±1 full-scale band-centre sine through `SbrProcessor` gives |W|² ≈ 2048·2^30 (±1%).
  - **Silent-HF oracle:** an injected stream with E start 0 and Q=30 on `rate_22050_mono.aac` (energy above kx is −62 dB). Full-band SNR ≥ 50 dB vs ffmpeg, both channels (our output is dual mono, D15; spike: 58 dB), core band ≥ 50 dB (spike: 59 dB). Lag **asserted** at 962; the first frame and the edges are excluded.
  - **Independent syntax check:** ffmpeg's per-band HF energy for each writer stream with non-zero E equals the dequantised 64·2^(E/a) within 0.5 dB, so the writer is not checked only against our own parser.
  - MP4: an LC `.m4a` ASC patched to hierarchical SBR → upsample-only, `TotalFrames` 2× LC, the edit list honoured at the output rate, `Seek` consistent; an implicit MP4 remux of the type-13 stream settles after `Open`; the mdhd timescale = core rate variant.
  - AacPcmSource: a file seek lands on the target frame with 2 discarded frames; a Prime of 3 frames × 4 raw blocks does not overflow the resampler.
  - Allocation (< 1024 B steady state; RobustnessTests :111-124, buffer sized `2*2048`) and real-time (< 0.1×, :126-140) on an SBR stream.
- **Done when:** HE plays at the right rate (core band only) when `Decode` is chosen, LC is byte-identical, and the oracle harness reports calibrated numbers.

### S3 `feat/sbr-header-freq-tables`: header, CRC, frequency tables, patches, limiter, requirements

- **Spec:** p518, p588-590, p700-707, p713-714, p726.
- **Parser:** Table 4.62 (CRC bits for type 14, `bs_header_flag`, return arithmetic `(num_sbr_bits + align + 4)/8`), Table 4.63 with Note 3 defaults (Errata C3); the rest is skipped by budget. Type 14: the 10-bit bs_sbr_crc_bits are read and consumed, CRC10 is computed as a diagnostic only (D10, Errata D6). The first header is reset=1.
- **k0** (p701): `TryBuild` switches on the 12 discrete internal rates (Errata D8), never on interval conditions. startMin/stopMin: 16000/22050/24000 → 3000/6000; 32000/44100/48000 → 4000/8000; 64000 and above → 5000/10000, each NINT(x·128/FsSBR). Offset rows: 16000, 22050, 24000 and 32000 each have their own row; 44100, 48000 and 64000 use the "44100 ≤ FsSBR ≤ 64000" row; 88200, 96000, 128000, 176400 and 192000 use the "FsSBR > 64000" row. k0 = startMin + offset row. At 64000, startMin uses the 5000 row and the offset uses the 44.1-64k row (ISO-literal; the errata gives no departure). Any other fsSbr fails the named requirement `UnsupportedInternalRate` → headerSeen=false, upsample-only, counted under `SbrInvalidFrames[UnsupportedInternalRate]`.
- **k2** (p702):
  - stop < 14: min(64, stopMin + Σ of the **first bs_stop_freq entries** of sort(stopDk)), with stopDk(p) = NINT(stopMin·(64/stopMin)^((p+1)/13)) − NINT(stopMin·(64/stopMin)^(p/13));
  - stop 14 → min(64, 2k0); stop 15 → min(64, 3k0).
- **fMaster** (Fig 4.39 p703, Fig 4.40 p704) as in the flowcharts, including the k2Diff walk, twoRegions (k2/k0 > 2.2449, the literal threshold; the errata says "approximately"), k1 = 2k0, the change clamp and the sorts. Errata §5.2 rules, also in code comments:
  - vDk0(k) and vDk1(k) are differences of NINT-rounded geometric borders (NINT(k0·(k1/k0)^((k+1)/numBands0)) − NINT(k0·(k1/k0)^(k/numBands0))), never NINT of the difference;
  - **vDk0 = sort(vDk0)** before its cumulative sum, and vDk1 = sort(vDk1) before its cumulative sum (after the change clamp when that branch runs);
  - check numBands > 0 (Fig 4.39) and numBands0 > 0 / numBands1 > 0 (Fig 4.40) **before** the k2Diff walk or the vDk loops run, and bound the k2Diff walk index to [0, numBands): with numBands = 0 and k2Diff ≠ 0 the walk would index vDk[−1] or vDk[numBands] (a flowchart simulation hit exactly this). Failure → `MasterBandsNotPositive`, no indexing.
- **Derived tables** (p705):
  - NHigh = NMaster − xover; NLow = ceil(NHigh/2);
  - **i(0) = 0; i(k) = 2k (even NHigh) or 2k−1 (odd), k ≥ 1**;
  - kx = fTableHigh(0); M = fTableHigh(NHigh) − kx;
  - NQ = max(1, NINT(noise_bands·log2(k2/kx))); iN(k) = iN(k−1) + INT((NLow − iN(k−1))/(NQ+1−k)).
  - Odd NHigh gives low borders 0, 1, 3, 5, …, so the first low band holds one high band (Errata C4/Table 6 "Low resolution").
- **Patches** (Fig 4.48): goalSb = NINT(2.048e6/FsSBR) (plan D14); bounded loops. **Compatibility acceptance (Errata D9):** construction may finish with six patches. If, after a pass that brings numPatches to 6, the loop would iterate again (sb ≠ kx+M), construction fails with `TooManyPatches` → headerSeen=false, element upsample-only, counted. That check runs **before** the next pass writes patchNumSubbands[numPatches], so no seventh slot is written. The final-patch discard (patchNumSubbands[numPatches−1] < 3 && numPatches > 1 → numPatches−−) runs after the loop, unchanged; kx and M are not changed by it (Errata C5).
- **Limiter** (Fig 4.41, p706-707):
  - limiter_bands 0 → [fTableLow(0), fTableLow(NLow)];
  - otherwise **concatenate** fTableLow and the interior patch borders (nrLim = NLow + numPatches − 1), sort, and let the `limTable[k] == limTable[k−1]` branch remove duplicates;
  - k does not advance after a removal;
  - membership is checked against patchBorders[0..numPatches], using the numPatches that remains after the final-small-patch discard; with six patches allowed (Errata D9) patchBorders has 7 entries and limTable NLow + 6.
- **Rounding:** NINT = `Math.Round(x, MidpointRounding.AwayFromZero)`; INT truncates.
- **Requirements** (p713-714), one predicate each:
  - k2 > k0;
  - k2−k0 (master width, Errata Table 6), evaluated at `TryBuild` time ("before processing envelopes"): FsSBR ∈ {16000, 22050, 24000, 32000} → ≤ 48; 44100 → ≤ 35; FsSBR ≥ 48000 (48000, 64000, 88200, 96000, 128000, 176400, 192000) → ≤ 32 (p713);
  - numBands, numBands0, numBands1 > 0 (checked before use, see fMaster); every vDk > 0;
  - xover < NMaster; kx ≤ 32; kx+M ≤ 64; NQ ≤ 5;
  - `UnsupportedInternalRate` (Errata D8); `TooManyPatches` (a seventh pass would be needed, Errata D9).
  - **numPatches ≤ 5 (ISO p713) is a separate non-fatal conformance check**: a six-patch build is accepted and only increments `SbrSixPatchHeaders` (Errata D9: "keep the compatibility acceptance and the bitstream conformance decision independent").
  - Failure → headerSeen = false, element upsample-only until the next usable header (D2, Errata D7).
- **Tests:**
  - startMin/stopMin for all 12 Errata D8 internal rates; the 6 offset rows; the 64k pitfall; k2 for stop 14/15; an off-set rate (e.g. 14700, 50000) fails `UnsupportedInternalRate` without throwing; §4.2 mapping: core 64000 → FsSBR 128000, not 96000.
  - **HeaderDefaults (Errata C3):** a header with extra_1 = extra_2 = 0 gives exactly freq_scale 2, alter_scale 1, noise_bands 2, limiter_bands 2, limiter_gains 2, interpol_freq 1, smoothing_mode 1. A header with extra_1 = 1 (freq_scale 0, alter 0, noise 3) followed by one with extra_1 = 0 gives 2/1/2, not the previous values.
  - **Limiter-only rebuild (Errata C3):** header A (limiter_bands 3) → header B equal except limiter_bands 1 → fTableLim rebuilt, `SbrResets` unchanged, indexNoise continues (no zero), and a df=1 envelope in B's frame decodes. Then a header with extra_2 = 0 → limiter_bands back to the default 2 and a limiter-only rebuild again.
  - Master-width boundaries (Errata Table 6): width 48 accepted and 49 rejected at 32000; 35/36 at 44100; 32/33 at 48000 and at 192000.
  - Forced `MasterBandsNotPositive`: k2 − k0 = 1, alter_scale 0 (numBands = 2·INT(1/2) = 0) → named failure, no exception.
  - Optional twoRegions threshold: k2/k0 = 27/12 = 2.25 → twoRegions; 56/25 = 2.24 → one region (no integer ratio with k ≤ 64 falls in (2.2449, 2.25)).
  - Worked examples, re-derived by hand in a test comment (both were independently confirmed by the spec review):
    - (44100,5,9,2,1,0,2) → fMaster [14,15,16,17,18,19,20,22,24,26,28,30,33,36,39,43,47], fTableLow [14,16,18,20,24,28,33,39,47], noise [14,18,28,47], kx 14, M 33;
    - (48000,7,10,2,1,1,2) → NHigh 15, fTableLow [16,17,19,22,26,30,35,41,49], noise [16,19,30,49];
    - plus (32000,3,14,1,0,0,2), freq_scale 0 with alter 0/1, and a constructed two-regions case with the change branch;
    - **Errata §5.3 worked example** (48000, 4, 14, 0, 0, 0, 2), limiter_bands 0. Expected exactly as the errata states: k0 = 12; k2 = 24; fMaster = fTableHigh = [12,13,…,24] (unit spacing, NHigh 12); fTableLow = [12,14,16,18,20,22,24]; NQ = 2 with noise bands [12,18) and [18,24), i.e. fTableNoise = [12,18,24]; fTableLim = [12,24]; crossover kx·FsSBR/128 = 4500 Hz. Hand check for the comment: startMin = NINT(4000·128/48000) = 11 and offset[4] = 1 on the 44.1-64k row; k2 = min(64, 2·12); numBands = 2·INT(12/2) = 12; NQ = NINT(2·log2(2)) = 2; iN = 0, 3, 6;
    - **Errata §6.2 / Table 7 six-patch example:** core 16000, FsSBR 32000, start 0, stop 10, xover 0, freq_scale 0, alter_scale 0. Expected: k0 = 10; fMaster = [10,11,…,53,55] (NMaster 44); kx = 10; M = 45; goalSb = 64, so the search starts at k = NMaster; numPatches = 6, not rejected; patches (source → destination, width) 1-5: [2,10) → [10,18), [18,26), [26,34), [34,42), [42,50), width 8 each; 6: [4,9) → [50,55), width 5. patchStartSubband = [2,2,2,2,2,4], patchNumSubbands = [8,8,8,8,8,5]; destination [10,55) = 45 bins ≤ 48; the last patch (5 bins) is retained; `SbrSixPatchHeaders` = 1. Hand check: startMin = NINT(4000·128/32000) = 16, offset row 32000 index 0 = −6 → k0 = 10; stop 10 → k2 = 55; numBands = 2·INT(45/2) = 44, k2Diff = 1 → last vDk = 2.
  - Limiter tables for limiter_bands 0-3, including a duplicate border, plus one test per Fig 4.41 branch when nOctaves·limBands < 0.49: (a) equal borders → remove k; (b) limTable[k] is not a patch border → remove k; (c) limTable[k] is a patch border and limTable[k−1] is not → remove k−1; (d) both are patch borders → keep both and advance k.
  - Patch cases: single, multi, final < 3 dropped (the §5.3 header gives one: see S5), goalSb ≥ kx+M, the six-patch Table 7 case.
  - **TooManyPatches forced failures** (derived by simulating Fig 4.48, not stated in the errata; re-derive by hand in the comment): (a) FsSBR 64000, start 0, stop 5, freq_scale 0, alter 0, xover 0, noise_bands 2: k0 = 6, k2 = 31, kx = 6, M = 25, goalSb = 32 ≥ kx+M so the search starts at NMaster; six patches [4,4,4,4,4,3] do not reach kx+M → rejected, no exception, `SbrInvalidFrames[TooManyPatches]` = 1; every other Table 6 check passes (width 25 ≤ 32, NQ = NINT(2·log2(31/6)) = 5). (b) FsSBR 48000, start 0, stop 7, freq_scale 0, alter 1, xover 1 → rejected. Assert no write past index 5.
  - **Exhaustive sweep** (≈1.6 M cases: 12 FsSBR × 16 × 16 × 4 × 2 × 8 × 4). Each case either fails a named requirement (including `TooManyPatches`) or satisfies all of:
    - fMaster strictly increasing, fMaster[0] == k0, fMaster[NMaster] == k2;
    - kx and M consistent with fTableHigh, and M == k2 − kx;
    - numPatches ∈ 1..6; patches tile [kx, patchBorders[numPatches]) (a dropped top patch leaves [patchBorders[numPatches], kx+M) uncovered);
    - every source satisfies p ≥ 1 and patchStartSubband + patchNumSubbands ≤ k0 (so every source bin has α computed, since φ/α run only for k < k0);
    - fTableLim strictly increasing within range;
    - NQ ∈ 1..5; iN(NQ) == NLow, so fTableNoise(NQ) == fTableLow(NLow) == k2, and fTableNoise is strictly increasing.
    - Nothing throws.
  - One forced-failure test per requirement.
  - CRC10 against a bit-serial reference in the test; the CRC computed over [typeStart+4+10, typeStart+8·cnt) equals the writer's value, and including the type nibble or the CRC field gives a different value. A flipped CRC bit → `SbrCrcErrors` == 1, `SbrInvalidFrames` == 0, header counted, PCM identical to the unflipped stream (Errata D6).
  - **CrcFieldDoesNotAffectPcm (Errata D6 / Annex A):** errata input "24 kHz mono. Explicit SBR present and PS off. Only one CRC bit differs between two packets." → "48 kHz mono, 2048 samples. The decoded PCM bytes agree within each numeric path." Type-14 payloads, sbrPresentFlag = 1, psPresentFlag = 0 (1 channel). PCM identical between the two streams; `SbrCrcErrors` differs (diagnostic only); `SbrInvalidFrames` == 0 in both. PCM-level part from S5.
  - **Errata Annex A six-patch end-to-end:** take `tests/fixtures/aac/rate_16000_mono.aac` with `SbrInjector` + `SbrStreamWriter`, header start 0, stop 10, xover 0, header_extra_1 = 1 with freq_scale 0, alter_scale 0, noise_bands 2, and header_extra_2 = 0. Decode → OutputSampleRate 32000, OutputFrameLength 2048, `SbrInvalidFrames` = 0, `SbrSixPatchHeaders` > 0, all samples finite. This ADTS stream is implicit, so it gives **2 equal channels** (D15); the errata row "16 kHz mono. Six-patch input … → 32 kHz mono, 2048 samples" implies explicit PS-off, so add an MP4/ASC variant with a tail ps = 0 that gives 1 channel. From S5 on, run it through the oracle harness as a diagnostic only (an oracle that applies the ISO 5-patch limit would legitimately go upsample-only here; no SNR gate).
  - Reset matrix: each of the 6 reset fields sets reset; the other fields do not; extra_1=0 after non-defaults → reset.
  - Random or truncated SBR payloads never escape `ReadFill`.

### S4 `feat/sbr-data-parse`: sbr_data, delta decoding, dequantisation

- **Spec:** p519-525, p708-713.
- **Parser:**
  - SCE.
  - **Coupled CPE** (Table 4.66): grid(0), **then copy grid 0 into channel 1 immediately**, dtdf(0), dtdf(1), invf(0), **then copy invf into channel 1**, env(0), noise(0), env(1), noise(1). dtdf(1) and env(1) read channel 1's bs_num_env/bs_num_noise/bs_freq_res.
  - **Uncoupled CPE:** grid ×2, dtdf ×2, invf ×2, env ×2, noise ×2. (Both orders match Errata C8.)
  - Then the harmonic flags: for a CPE, in **both** coupled and uncoupled modes, bs_add_harmonic_flag[0] (+ NHigh bits of bs_add_harmonic[0] if set), then bs_add_harmonic_flag[1] (+ NHigh bits); never shared or copied under coupling, which shares only grid and invf (Errata C8; Table 4.66 p521, Table 4.74 p525).
  - Then `bs_extended_data`: size 4 + esc 8, **no −1**; loop `while num_bits_left > 7` over 2-bit ids.
  - **In v1, every id, including 2 (PS), consumes all of `num_bits_left`.** ps_data length is only known by parsing it. The handler records `(id, start, remaining)` for P1.
- **Grid** (Table 4.69):
  - ptr_bits by integer bit length (1→1, 2→2, 3→2, 4→3, 5→3);
  - **L_E is accepted inside the parser, right after the field that sets it and before any bs_freq_res bit is read or any border or r() entry is stored** (Errata C6 "calculate borders before consuming scalefactors"): FIXFIX after the 2-bit tmp (L_E = 2^tmp; tmp = 3 → 8 → reject); FIXVAR/VARFIX after bs_num_rel (max 4, always OK); VARVAR after bs_num_rel_0/1 (L_E = n0 + n1 + 1, up to 7 → reject if > 5). Rejection returns invalid (`SbrInvalidFrames[InvalidGrid]`) and the rest of the FIL budget is skipped, so t_E[6]/r[5] are never indexed with L_E = 7 or 8. Then t_E and t_Q are built and checked before sbr_dtdf/sbr_envelope are consumed;
  - freq_res bits in transmission order (Errata Table 8): FIXFIX one bit shared by all envelopes (r(l) = bit for every l); FIXVAR last envelope first (reversed); VARFIX and VARVAR first envelope first;
  - relative border code u = 2u+2 time slots (rel_bord = 2·tmp+2); L_Q = 2 if L_E > 1, else 1;
  - t_E (p708-709): absBordLead = 0 (FIXFIX/FIXVAR) or bs_var_bord_0 (VARFIX/VARVAR); absBordTrail = numTimeSlots (FIXFIX/VARFIX) or numTimeSlots + bs_var_bord_1 (FIXVAR/VARVAR). t_E(0) = lead; t_E(l) = lead + Σ_{i<l} relLead(i) for 1 ≤ l ≤ nRelLead; t_E(l) = trail − Σ_{i<L_E−l} relTrail(i) for nRelLead < l < L_E; t_E(L_E) = trail. FIXFIX uses relLead = NINT(numTimeSlots/L_E) with nRelLead = L_E−1 (errata: "even spacing with rounded step");
  - t_Q: L_E = 1 → L_Q = 1, t_Q = [t_E(0), t_E(1)] (the pointer is ignored for t_Q but still feeds l_A in Table 4.176). L_E > 1 → t_Q = [t_E(0), t_E(mb), t_E(L_E)] with Table 4.174 middleBorder: FIXFIX L_E/2 for every pointer; VARFIX pointer 0 → 1, 1 → L_E−1, p > 1 → p−1; FIXVAR/VARVAR pointer 0 → L_E−1, 1 → L_E−1, p > 1 → L_E+1−p;
  - FIXFIX with L_E=1 forces amp_res=0 for the rest of that element's parse; the working copy is reloaded from the header every frame (H1; probed in S7). Errata C8 confirms the FIXFIX/1 → 1.5 dB rule but does **not** say whether ch0's FIXFIX/1 forces 1.5 dB on ch1 of an uncoupled CPE, so the H1 probe stays.
- **Grid validation** (p708-709, Tables 4.174/4.176): t_E strictly increasing (Errata C6 "reject non-increasing SBR borders"; covers VARVAR whose lead plus relatives cross the trail); t_Q strictly increasing; t_E(L_E) ≤ numTimeSlots+3; L_E ∈ {1,2,4} (FIXFIX) or ≤ 5 (parser check above); **1 ≤ middleBorder ≤ L_E−1 only when L_E > 1** (otherwise every one-envelope frame would be rejected); l_A ∈ [−1, L_E]. An out-of-range mb leaves t_Q non-increasing → D10 invalid frame, counted, no exception.
- **Envelope and noise:**
  - df=0: start value (level 7 bits at amp 0 or 6 at amp 1; balance 6/5) then f_huff;
  - df=1: t_huff;
  - balance tables for coupled ch1; noise uses the 3.0 dB tables with a 5-bit start;
  - the df columns in 4.A.78 are inverted; follow the syntax (df=1 = time).
- **Delta decoding** (p710-711):
  - δ=2 for coupled ch1 (it also scales the start value);
  - df = 0: E(k,l) = Σ_{i≤k} δ·E_Delta(i,l), where E_Delta(0,l) is the absolute start value (frequency deltas are cumulative from the current row's start, Errata C7);
  - time reference E′(·, L′E−1) with r′; no mapping for noise (noise prediction uses the corresponding noise band); in coupled mode ch1 predicts from the previous **balance** row (§3.3);
  - both mapping directions (Errata C7), as precomputed index maps built with the tables (rebuilt on header reset), used within a frame (l ≥ 1, g = r(l−1)) and across frames (l = 0, g = r′(L′E−1)): current r(l) = 1, reference g = 0 (low → high): for each high band k use i with fTableLow(i) ≤ fTableHigh(k) < fTableLow(i+1); current r(l) = 0, reference g = 1 (high → low): for each low band k use i with fTableHigh(i) = fTableLow(k); equal resolutions use the identity;
  - df=1 at l=0 with invalid history or a changed coupling/table size → D10, and the element stays on the fallback until the next usable header (D2, Errata D7).
- **Dequantisation** (p712-713):
  - a = 2 (amp 0) or 1; E_Orig = 64·2^(E/a); Q_Orig = 2^(6−Q);
  - coupled E_L/R = 64·2^(E0/a+1)/(1+2^(±(P−E1)/a)) with P = panOffset[amp_res];
  - Q_L/R = 2^(7−Q0)/(1+2^(±(12−Q1)));
  - **position-dependent range checks (Errata D10 departure):**
    - NOISE (level and balance, coupled or not): check Q ∈ [0, 30] on every **differentially** reconstructed value (all bands of a df_noise=1 floor; bands k ≥ 1 of a df_noise=0 floor). The absolute start value (band 0 of a df=0 floor) comes straight from the 5-bit field and is **not** checked: a level start of 31 is accepted, and so is a balance start up to 31×2 = 62. A coupled balance Q1 = 26 reached by a delta is accepted, although ISO limits Q1 to [0, 24];
    - ENVELOPE: check E ∈ [0, 127] on every differentially reconstructed value (df_env=1 all bands; df_env=0 bands ≥ 1). Absolute starts fit by construction (7 bits ≤ 127; balance 6 bits ×2 ≤ 126). This rejection has no ISO counterpart: 4.6.18.3.6 (p713-714) bounds only Q/Q1 and the Huffman range, not E (nor a coupled balance E1 above 2·panOffset). Count it under its own reason `SbrInvalidFrames[EnvelopeRange]` (kept separate from the ISO-backed noise `RangeCheck`) and mention it in the `SbrEnvelopeDecoder` doc note as "Errata D10: compatibility rejects E ∉ [0,127] reached by a delta; ISO would decode it";
    - "E1 and Q1 even" is not a failure path: δ = 2 makes them even by construction (`Debug.Assert` at most);
    - a failed check → `SbrInvalidFrames[RangeCheck]` (noise) or `SbrInvalidFrames[EnvelopeRange]` (envelope) and the sticky Errata-D7 fallback (plan D2) for that element;
    - ISO distinction: accepted values that violate the 2009 ranges (4.6.18.3.6 p713: coupled Q1 ∉ [0, 24], absolute noise start > 30) are counted in `SbrIsoRangeDepartures`, never rejected. The opposite case (rejected although ISO would decode it: E ∉ [0,127] by delta) is `SbrInvalidFrames[EnvelopeRange]`. Doc note in `SbrEnvelopeDecoder` citing Errata D10 vs 4.6.18.3.6.
  - Same as errata §8.2: T = 128·2^(E0/a), R = 2^((P−E1)/a), left = T/(1+R), right = T·R/(1+R); noise T = 2^(7−Q0), R = 2^(12−Q1). After coupled dequantization, HF generation and adjustment run per channel on E_LeftOrig/E_RightOrig and Q_OrigLeft/Q_OrigRight (p712; Errata C8).
- **Tests:**
  - writer → parser round trips for every class, coupled and uncoupled, including a coupled CPE with L_E ≠ 1 that fails if the grid copy is late;
  - ptr_bits; FIXVAR reversal ([0,1,1] → [1,1,0]); VARFIX bits [0,1,1] → r = [0,1,1] (not reversed); FIXFIX with L_E = 4 consumes exactly 2 (class) + 2 (tmp) + 1 (freq_res) bits and yields r = [b,b,b,b] for b = 0 and 1; the FIXFIX/1 start width 6→7 including the cross-channel CPE case;
  - **Errata C6 L_E rejection:** FIXFIX tmp = 3 (8 envelopes) → invalid frame, no exception, no out-of-range write; VARVAR n0 = 3, n1 = 3 (L_E = 7) → invalid; VARVAR n0 = 2, n1 = 3 (L_E = 6) → invalid; VARVAR var_bord_0 = 3, n0 = 3, rel0 = [8,8,8] (lead 3 → 27 > trail) → non-increasing → invalid;
  - one enumerated t_E test per class; derived VARVAR example (computed from the spec, not printed in the errata): var_bord_0 = 1, var_bord_1 = 2, n0 = 1 with u = 0, n1 = 1 with u = 1, numTimeSlots 16 → t_E = [1, 3, 14, 18];
  - extension 15 + esc 3 = 18 bytes vs fill 17; fill bits = `(8cnt−4−num_sbr_bits) % 8` (already matches Errata C2);
  - overrun → D10, and the next element still parses;
  - t_E/t_Q/middleBorder/l_A by enumeration, including FIXFIX 15-slot ([0,8,15]); invalid pointer, middleBorder or L_E > 5 → invalid frame with no exception;
  - **Errata C6 / Table 9 row 1** (grid-level only; 960 framing stays refused): `SbrGrid.Build(numTimeSlots: 15)`, FIXFIX, tmp = 2 (L_E = 4) → t_E = [0, 4, 8, 12, 15], t_Q = [0, 8, 15] (L_Q = 2, middleBorder = 2); the step is NINT(15/4) = NINT(3.75) = 4 under `MidpointRounding.AwayFromZero`;
  - t_Q matrix (Table 4.174): FIXFIX L_E = 2 → mb 1, L_E = 4 → mb 2. FIXVAR/VARVAR: L_E = 4, p = 2 → 3; p = 3 → 2; p = 4 → 1; p = 5 → 0 → invalid; L_E = 5, p = 7 → −1 → invalid. VARFIX: L_E = 4, p = 3 → 2; p = 5 → 4 = L_E → invalid; L_E = 2, p = 3 → 2 → invalid. L_E = 1 with any pointer → t_Q = [t_E(0), t_E(1)], accepted;
  - delta decoding: δ=1/2, both mappings on the 48k odd-NHigh table, a cross-frame l=0 delta with r′ ≠ r, a noise time delta, df=1 without history → D10 (sticky until the next usable header);
  - **Errata C7 / Table 9 row 2 (low → high)**, tables injected directly (no header): fTableHigh = [12,13,15,17,20,24] (NHigh 5), fTableLow = [12,13,17,24] (NLow 3), δ = 1, all time deltas 0. Case A across frames: E′(·, L′E−1) = [4,6,9], r′ = 0, l = 0, r(0) = 1, df = 1 → [4,6,6,9,9]. Case B within a frame: envelope 0 low-res [4,6,9], envelope 1 high-res df = 1 → [4,6,6,9,9]. Variant δ = 2 with zero deltas → same;
  - **Errata C7 / Table 9 row 3 (high → low)**, same tables: E′ = [3,5,7,9,11], r′ = 1, r(0) = 0, df = 1, zero deltas → [3,5,9]; also within a frame;
  - **Errata C8 coupled histories:** two consecutive coupled frames, frame 2 df=1 on both channels: ch0 = previous level + δ1·Δ, ch1 = previous balance + 2·Δ;
  - **Errata C8 / Table 10 start widths** (parameterized): (amp 0, level) 7 bits; (amp 0, balance) 6 bits, value ×2; (amp 1, level) 6 bits; (amp 1, balance) 5 bits, ×2; noise level 5 bits; noise balance 5 bits, ×2. Each writes start = v and asserts the decoded index (v or 2v) and the bit consumption;
  - **Errata C8 harmonics:** a coupled CPE with add_harmonic only on ch1 (flag[0] = 0, flag[1] = 1 with one band set) parses with exact closure, S_IndexMapped is non-zero only for ch1, and `SbrSinusoidFrames` counts it;
  - **ErrataD10_PositionDependentRangeChecks** (Errata D10; coupled CPE, and an SCE for the level-only cases): (a) coupled noise balance reaching an even index 26 through a delta → accepted, HF decoded, `SbrInvalidFrames` unchanged, `SbrIsoRangeDepartures` +1; (b) a noise delta reconstruction reaching 32 (balance) or 31 (level), or −1 → that element falls back and stays off until the next usable header; (c) an absolute noise level start of 31 → accepted (unchecked), `SbrIsoRangeDepartures` +1; (d) an absolute noise balance start of 31 → index 62 accepted (unchecked), `SbrIsoRangeDepartures` +1 (ISO Q1 ∈ [0, 24], p713); (e) an envelope delta reconstruction reaching 128 or −1 → fallback, `SbrInvalidFrames[EnvelopeRange]` == 1; (f) exactly 127 or 0 by delta → accepted;
  - dequant identities: E=0, a=2 → 64; E=4, a=2 → 256; Q=6 → 1; coupled E1 = P → equal channels; Q1 = 12 → Q_L = Q_R = 2^(6−Q0); the amp_res force changes a and P;
  - **CoupledDequant_ErrataExample** (Errata §8.2 EXAMPLE; inputs are reconstructed post-δ indices): (1) amp_res = 1 (a = 1, P = 12), E0 = 8, E1 = 10 → E_LeftOrig = 6553.6, E_RightOrig = 26214.4, sum 32768 (T = 128·2^8); (2) E1 = 12 → 16384 / 16384; (3) noise Q0 = 6, Q1 = 12 → Q_OrigLeft = Q_OrigRight = 1. Relative tolerance 1e-9;
  - **Errata C1 id-2 handling:** the S2 PS-off mono stream and the CPE stream now assert `PsIgnoredPayloads` > 0, with exact extension-loop closure;
  - **syntactic closure** on every synthetic and injected stream: `bitsParsed + fillBits == 8cnt−4`, fillBits < 8, and the extension loop ends exactly on budget; also assert the reader start is typeStart+4 and its length 8·cnt−4 (Errata C2).

### S5 `feat/sbr-hf-mono`: HF generation and adjustment for an SCE, including limiter and boost

- **Spec:** p718-732.
- **X_Low** (p719-720): slots 0..7 from W′ masked by k′x; slots 8..39 from W masked by kx.
- **HF generation** (p724-726):
  - φ_k(i,j) over 38 terms for all k < k0, in double;
  - d = φ22φ11 − |φ12|²/(1+εInv); α1 = (φ01φ12 − φ02φ11)/d or 0; α0 = −(φ01 + α1·conj(φ12))/φ11 or 0; both 0 if |α0|² ≥ 16 or |α1|² ≥ 16;
  - chirp: Table 4.175, 0.75/0.25 or 0.90625/0.09375, < 0.015625 → 0;
  - X_High(k, l+2) = X_Low(p, l+2) + bwArray(g(k))·α0(p)·X_Low(p, l+1) + bwArray(g(k))²·α1(p)·X_Low(p, l) for RATE·t_E(0) ≤ l < RATE·t_E(L_E) (p725). k = kx + x + Σ_{q<i} patchNumSubbands(q) is the **destination**, p = patchStartSubband(i) + x the **source**; α0/α1 are indexed by the source p; g(k) is the noise band of the destination, fTableNoise(g(k)) ≤ k < fTableNoise(g(k)+1). Code comment (Errata C5, §9.3): "source chooses p; noise table (by destination k) chooses bandwidth; limiter table (by destination k) groups gains".
  - HfAdjuster loops (mapping, E_Curr, gains, limiter, noise and sinusoid addition, Y assembly) cover all of [kx, kx+M); M is not shrunk when the final patch is discarded, and E_Curr = 0 there is a valid input (Errata C5).
- **HF adjustment** (p727-731), **including the limiter and boost**; only smoothing is deferred (h_SL = 0 in S5):
  - **Mapping** (p727-728; Errata C11 "three maps"):
    1. E_OrigMapped: E_Orig(i,l) replicated over F(i,r(l)) ≤ m+kx < F(i+1,r(l)) (fTableLow if r = LO, fTableHigh if HI);
    2. Q_Mapped: the **active** noise floor k(l) with RATE·t_E(l) ≥ RATE·t_Q(k(l)) and RATE·t_E(l+1) ≤ RATE·t_Q(k(l)+1), replicated over fTableNoise(i) ≤ m+kx < fTableNoise(i+1);
    3. S_IndexMapped: only at the integer midpoint INT((fTableHigh(i)+fTableHigh(i+1))/2) of its **high-resolution** band, gated by δStep (from l ≥ l_A or S′IndexMapped per absolute subband).
    - Then S_Mapped = δS: flag **every** bin of the envelope band at resolution r(l) if any S_IndexMapped bin inside it is 1 (used only for the G branch).
  - **E_Curr:** interpol_freq 1 per bin over slots RATE·t_E(l)+2 … RATE·t_E(l+1)+1, divided by Δslots; interpol_freq 0: averaged **jointly** over the same slots and every bin k_l..k_h of the envelope band of the current resolution r(l) (F(p,r(l)) ≤ k < F(p+1,r(l))), divisor Δslots·(k_h−k_l+1), and the result replicated to every bin of that band (p729; Errata C11).
  - **Levels and gain** (all amplitude factors, Errata §10.2; the limiter compares amplitudes, not energies): Q_M = √(E·Q/(1+Q)); S_M = √(E·S_IndexMapped/(1+Q)); G = √(E/((ε+E_Curr)(1+δ(l)Q))) when S_Mapped(m,l) = 0 (no sinusoid anywhere in the envelope band), or √(E/(ε+E_Curr)·Q/(1+Q)) when S_Mapped(m,l) ≠ 0 (whole band flagged, Errata C11); δ(l) = 0 at l_A or lAPrev (lAPrev = 0 if l′A == L′E, else −1; first frame: l′A = L′E = 0).
  - **Limiter** (p730): G_MaxTemp = √((ε0+ΣE_OrigMapped)/(ε0+ΣE_Curr))·limGain, where the sums run over **destination** bins of one limiter band, i = fTableLim(k)−kx … fTableLim(k+1)−1−kx (membership by destination index, never source p, Errata C5); G_Max(m) uses k(m) with fTableLim(k(m)) ≤ m+kx < fTableLim(k(m)+1); G_Max = min(·, 1e5); Q_MLim = min(Q_M, Q_M·G_Max/G) guarding G=0; G_Lim = min(G, G_Max). **ε0 is the float-path epsilon 2^-23 (Errata D11 departure), not the printed 10^-12**; gains stay in double per §3.1 (the errata comparison holds energy inputs fixed; only the epsilon value is the departure).
  - **Boost** (p730-731): G_BoostTemp = √((ε0+ΣE)/(ε0+Σ(E_Curr·G_Lim² + S_M² + δ′·Q_MLim²))) over the same destination limiter band, with δ′ = 0 if S_M ≠ 0 or l ∈ {l_A, lAPrev}. The denominator uses the **clipped** gain and the reduced noise (errata "recompute the band energy using the clipped gain and eligible noise and sine components"). G_Boost(m,l) = min(G_BoostTemp(k(m),l), 1.584893192) (4 dB), applied to all three amplitudes: G_LimBoost = G_Lim·G_Boost, Q_MLimBoost = Q_MLim·G_Boost, S_MBoost = S_M·G_Boost (p731). Same ε0 (Errata D11).
  - **Assembly** (p732):
    - Q_Filt = 0 at l_A, lAPrev or S_MBoost ≠ 0;
    - W1 = G_Filt·X_High;
    - W2 = W1 + Q_Filt·V[f] with f = (indexNoise + (i − RATE·t_E(0))·M + m + 1) mod 512, computed directly per (m, i) (+M per QMF sample, Errata C12); the next frame's indexNoise is f at the last (m = M−1, i = RATE·t_E(L_E)−1);
    - ψ uses f_s = (indexSine + i − RATE·t_E(0)) mod 4 and the sign (−1)^(m+kx);
    - indexNoise = last f; indexSine = (last f_s + 1) mod 4.
- **X assembly** (p719-721):
  - l < lTemp: X_Low below k′x, Y′(k, l+2+l_f) (the previous Y slots 34..39 from the double buffer) below k′x+M′, 0 above;
  - otherwise: X_Low below kx, Y below kx+M, 0 above;
  - a t_E(0) that differs from the previous trailing border is **only counted** (`SbrBorderMismatch`), never discarded; the spec defines X for any lTemp. This matches Errata C9 (previous crossover and stop border in the overlap, current borders after it). lTemp = max(RATE·t′E(L′E) − l_f, 0), mirroring the errata's max(2×18−32, 0); the result is the same because absBordTrail ≥ numTimeSlots by syntax.
  - **First fallback frame after an SBR frame with lTemp > 0 (probe-gated; Errata D7 "prior overlap … can still contribute to the first fallback samples", Errata C10).** The spec (p720-721) is silent. Readings: (A, current D2) pure-upsampling X for every slot, dropping the previous Y′ overlap; (B) for l < lTemp, X = X_Low(k,l+2) for k < k′x, Y′(k, l+2+l_f) for k′x ≤ k < k′x+M′, 0 above; for l ≥ lTemp, X_Low(k,l+2) for all k < 32. Either way k′x = 32, M′ = 0, lTemp = 0 afterwards. The same probe decides whether X_Low slots 0..7 of that fallback frame use W′ unmasked (pure-upsample X_Low, as now) or masked by k′x. Adopt the reading that matches ffmpeg and record it in D2 and in a code comment naming the fixture (same procedure as H1/H3).
- **Tests:**
  - α: a complex exponential (α0 = −e^{iω}, bw=1 whitens, bw=0 copies); AR(2) recovery within 1e-3; the |α| rule; φ11 = 0; all 16 Table 4.175 transitions; both smoothing branches; the threshold; optional boundary |α0| exactly 4 → both zeroed ("reaches 4", ≥).
  - **Errata §9.3 chirp example** (one noise band): frame 1 invf′ = Off, bwArray′ = 0, invf = Low → newBw = 0.6, rising branch tempBw = 0.90625·0.6 + 0.09375·0 = 0.54375 (assert within 1e-15). Frame 2 invf′ = Low, invf = Off → newBw = 0.6 (pair-specific target, Table 4.175 row Low / column Off, not 0.0); derived from the spec: 0.6 ≥ 0.54375 → 0.90625·0.6 + 0.09375·0.54375 = 0.5947265625. Derived threshold case: invf′ = Intermediate, invf = Off → newBw 0.0, falling branch tempBw = 0.25·bw′; bw′ = 0.0625 → 0.015625 (kept, ≥ 1/64); bw′ = 0.06 → 0.015 → 0.
  - **One source, two destinations (Errata C5/§9.3):** one source p feeds two destinations in different noise bands with different invf modes → the same α(p), a different bw per destination.
  - Patch map; slot range exactly RATE·t_E(0)..RATE·t_E(L_E)−1; the W′ mask uses k′x across a kx change.
  - **Errata C5 patch map (Table 7 header:** FsSBR 32000, start 0, stop 10, xover 0, linear, alter 0, noise_bands 2): destinations 50..54 → sources 4..8 (errata), destinations 10..49 → p = 2 + ((k−10) mod 8). Derived: NQ = NINT(2·log2(5.5)) = 5, NLow = 22, iN = 0,4,8,12,17,22 → fTableNoise = [10,18,26,34,44,55]; assert g(k) = 4 for k = 50..54 (taken from the destination; the sources 4..8 are below kx and in no noise band) and that bwArray(4) is the value applied.
  - **Errata C5 discarded patch** ("zero generated energy and zero final output are different conditions"), with the §5.3 header (48000, start 4, stop 14, linear, alter 0, xover 0, noise_bands 2). Derived by simulating Fig 4.48 (re-derive by hand in the comment): goalSb 43 ≥ kx+M = 24; patch 1 source [2,12) → [12,22) (10 bins); patch 2 [22,24) has width 2 < 3 and is discarded, numPatches = 1. Assert X_High(k,·) == 0 for k ∈ {22, 23} after HF generation; with Q < 30 or bs_add_harmonic set in the band covering 22-23 the output there is non-zero; with E start 0, Q = 30 and no sinusoid it is ~0; the E_Curr = 0 path gives finite gains (the limiter caps them).
  - Mapping on the odd-NHigh table; the S_IndexMapped midpoint; δStep from S′ across a reset (S′ kept); every l_A row; lAPrev, including the first frame = 0.
  - **Errata C11 mapping:** (a) with r(l) = LO, a sinusoid at a high-res midpoint flags S_Mapped = 1 for every bin of the enclosing low-res band while S_IndexMapped is 1 only at the midpoint; (b) L_E = 2, L_Q = 2 → envelope 0 uses noise floor 0 and envelope 1 floor 1; (c) L_E = 4, L_Q = 2 → each envelope maps to the floor whose span contains it.
  - **Errata C11 E_Curr example:** an envelope band of two QMF bins with constant |X| = 2 and 4 (time-averaged energies 4 and 16) over RATE·t_E(l)+tHFAdj … RATE·t_E(l+1)−1+tHFAdj: interpol_freq = 1 → E_Curr = [4, 16]; interpol_freq = 0 → [10, 10].
  - G both branches; the 1e5 cap; every limGain; Q_MLim with G=0; the boost cap and δ′.
  - **LimiterEpsilon_ErrataD11:** one limiter band with ΣE_OrigMapped = 1e-8 and ΣE_Curr = 0, limGain 1.0. √((ε0+ΣA)/(ε0+ΣC)) with the shipped ε0 = 2^-23 → ≈ 1.0411 (within 1e-4); with `Eps0Iso` = 1e-12 → ≈ 100.005 (documents the ISO value); the errata's fixed-path value ≈ 1.0005 (ε ≈ 1e-5) is cited in the comment only. A twin for the boost denominator proves the boost uses the same ε0.
  - **Boost_RatioImplyingTwo_UsesCap:** a limiter band whose residual-energy ratio is 4 (implied boost 2) → G_Boost = 1.584893192 exactly, and G_LimBoost, Q_MLimBoost and S_MBoost each equal their unboosted value × 1.584893192. Below-cap case: ratio 2.25 → boost 1.5.
  - Noise index advance (start + slots·M mod 512); indexSine not cleared on reset; sinusoid sign parity.
  - **Sine index (Errata C12):** the phase advances by exactly one per QMF slot modulo 4 and carries across frames: 32 slots from indexSine = s → next start s; a VARVAR frame of 30 slots → (s+2) mod 4; φRe = [1,0,−1,0], φIm = [0,1,0,−1].
  - **Sinusoid replaces noise only at its coordinate (Errata C12):** in an envelope band with one sinusoid, Q_Filt is 0 only at the sinusoid's midpoint bin (S_MBoost ≠ 0) while the other bins keep their noise, although G uses the S_Mapped ≠ 0 branch for the whole band.
  - lTemp split with a previous VARVAR trailing border 18 → lTemp 4, using Y′ from the double buffer. **Errata C9 crossover change:** frame N with k′x = 18 and k′x+M′ ≥ 22, VARVAR var_bord_1 = 2 (t′E(L′E) = 18), nonzero Y in slots 34..37; frame N+1 has a header reset giving kx = 22. Assert lTemp = max(2·18 − 32, 0) = 4 and that Y′, k′x, M′ and lTemp survive the header reset. For k = 18..21: slots 0..3 X = Y′(k, l+2+32) bit-equal (previous HF); slots 4..31 owned by X_Low(k, l+2), never by Y′ or Y; within that, slots 4..5 read X_Low(k, 6..7) = W′ masked by k′x = 18 and are **zero** (p720; the errata names ownership only); slots ≥ 6 equal W(k, l−6), unmasked since k < kx = 22. For l < 4, bins ≥ k′x+M′ are 0; for l ≥ 4, bins in [22, 22+M) come from the current Y.
  - **Fallback-overlap probe (Errata D7/C10, see X assembly):** frame N valid SBR, VARVAR var_bord_1 = 2 (lTemp 4) with strong HF; frame N+1 has no SBR payload. Measure HF energy above k′x·Fs/128 in output QMF slots 0..3 of N+1 against ffmpeg `aac` under readings A and B (core-band continuity for scale); keep the matching one and record it.
  - Upsample-only → VARVAR with var_bord_0 > 0: no discard, counted.
  - Scale: a full-scale sine plus a crafted E gives HF band energy 64·2^(E/a) within 0.5 dB.
  - **Black-box** (mono core: both our channels against both reference channels; assert our L == R bit-exact with `PsFrames == 0` and the channel count equal to the reference):
    - silent-HF full band ≥ 50 dB;
    - core band ≥ 50 dB;
    - a **gate fixture with smoothing_mode = 1** (h_SL = 0) and any limiter or frame class: full-band gate (§6.3);
    - per-(band × envelope) energy as a diagnostic.
  - **goalSb probe (D14), optional confirmation diagnostic only:** errata §6.2 settles goalSb = NINT(2.048e6/FsSBR) and the S3 Table 7 unit test pins it. If run: FsSBR 44.1k with k2 > 46 and a single core sine below kx; the HF image peaks must match ffmpeg.
  - **Errata D6 PCM check:** `CrcFieldDoesNotAffectPcm` (S3) at PCM level, with non-zero HF.
- **Done when:** mono HE with smoothing off matches the oracle at the full-band gate.

### S6 `feat/sbr-smoothing`: smoothing (full HQ mono)

- **Spec:** p731-732.
- **What:**
  - h_SL = 4 when smoothing_mode = 0 (five-tap smoothing on); smoothing_mode = 1 (default) bypasses it (Table 4.111 p590; Errata C12);
  - G_Temp(m, i+h_SL) = G_LimBoost(m, l), with history columns **relative to RATE·t_E(0)**, so the first written column directly follows the 4 history columns;
  - G_Filt = Σ_{j=0}^{h_SL} G_Temp(m, i−j+h_SL)·hSmooth(j) (j=0 newest, weight 1/3), bypassed at l_A, lAPrev or h_SL = 0;
  - Q_Filt likewise, or 0 as in S5;
  - keep the last 4 columns, rolled at every non-reset boundary even when smoothing_mode = 1 (§3.3; the spec text on p731 is silent on the toggle; this follows Errata C12); refill on reset=1 or the first frame.
- **Tests:**
  - step-input direction (1/3·new + 0.3015·previous …);
  - h_SL = 0 passthrough; the refill (all 4 history columns equal envelope 0's values for every m in [0,M)); the header default smoothing_mode 1 → no smoothing;
  - **Errata C12 toggle:** frame A with smoothing_mode = 1, frame B with smoothing_mode = 0 and no reset → B's first slot uses A's last four values with hSmooth weights;
  - VARVAR with var_bord_0 > 0 (history adjacency);
  - full-band gate on every mono fixture; per-band energy within ±0.5 dB diagnostic;
  - **measure performance** (R7).

### S7 `feat/sbr-cpe-multichannel`: CPE, LFE, multichannel

- **What:**
  - coupled CPE (shared grid/invf/amp_res, balance tables, coupled dequant);
  - uncoupled CPE;
  - one SbrElement per SCE/CPE keyed by first output channel;
  - LFE and non-SBR channels on the delay-matched upsample-only path;
  - D9: independent CCE as an SBR owner (single-channel syntax, own SbrChannel, time-domain mix at the output rate after SBR);
  - the `ElementEnds` hook for multichannel injection.
- **Tests:**
  - stereo fixtures, coupled and uncoupled (`SbrCoupledFrames` and `SbrUncoupledCpeFrames` > 0), full-band gate per channel;
  - a mid-stream coupling switch invalidates history and still decodes;
  - 5.1 LFE alignment: the same tone on C and LFE → 0-sample relative offset, and the lag is identical across channels vs ffmpeg;
  - **Independent CCE + SBR (Errata C2 Table 5):** (a) a synthetic stream SCE+FIL, independent CCE (target the SCE, list-0 gain) + FIL(SBR) → decodes, and the CCE contribution equals a separately SBR-decoded mono stream of the CCE scaled by the gain, delay-aligned (0-sample offset); (b) an independent CCE without a FIL → upsample-only CCE contribution, no exception; `SbrCceElements` > 0. ffmpeg's behaviour on such streams is diagnostic only;
  - **H1 probe:** an uncoupled CPE with only ch0 FIXFIX/1 and header amp_res = 1; decode both readings against ffmpeg and keep the one that matches;
  - **H3 probe:** a df=1 first frame; compare D10 output energy against ffmpeg. Record both outcomes in comments citing the test.

### S8 `feat/sbr-enable`: hardening, seek, performance, turn it on

- **Robustness:**
  - extend RobustnessTests (:42-96) to HE with truncation, bit flips and random payloads; only `AacException` escapes;
  - `float.IsFinite` on every sample; a NaN guard after synthesis flushes the channel's SBR state and counts it;
  - recovery within ≤ 2 frames;
  - **an every-frame-invalid SBR stream** must still meet the allocation and speed bars (D8).
- **Bars:** allocation < 1024 B steady state over 200 frames; HE stereo 48 kHz output < 0.1× real time. If the speed bar fails, raise it with the user rather than loosening it silently.
- **Seek** (§6.4).
- **Flip** the default to `Decode` and every consumer in §4.6, plus the doc updates in §4.4-§4.5. S9 must have landed first (the Errata D2 equal-rate tests depend on it).
- **Docs:** design-note entry "Errata D11 limiter/boost epsilon: ISO 1e-12 vs compatibility 2^-23" and the §1.2 departure list with their ISO-distinction counters.
- **Rework refusal tests:**
  - InspectorTests.cs:38-46 and :56-70;
  - Mp4AacTests.cs:144-154 (`Open_HeAac_IsRefused` → `Open_HeAac_Plays`) and :183;
  - Playback.Miniaudio AacPlaybackTests.cs ~:214, ~:504, ~:549-564;
  - `AacTestData.FillFrame` stays LC (ownerless, Errata D4).
- **Optional:** an `AIBELL_AAC_VECTORS` gate for 14496-26 HE conformance streams (`Assert.Ignore` when absent; never committed).
- **Docs:** see Q6. Also fix the dangling `aac-decoder.md` reference (AacDecoder.cs:39) and add the oracle licensing note to `tests/fixtures/README.md`.
- `./make.sh coverage`.

### S9 `feat/sbr-downsampled` (required; lands before S8 flips the default)

Errata D2/D5 make the equal-rate path reachable (leading AOT 5/29 with ext = core, equal-rate tails with a first-block payload, Errata Table 4 "Downsampled SBR": core N 1024, Fc/Fg 48/96 kHz, Fo 48 kHz, 1024 PCM samples).

- **What:** `QmfSynthesis32` (Fig 4.44, p716-717):
  - shift v by 64;
  - v[n] = Σ_{k<32} Re(X/64·e^{iπ(k+0.5)(2n−127.5)/64});
  - g[64n+k] = v[128n+k] and g[64n+32+k] = v[128n+96+k];
  - w = g·c[2n]; out = Σ_{n<10} w[32n+k].
  - ext == core (leading AOT 5/29, or a deferred equal-rate tail with a first-block payload): OutputFrameLength 1024, output = core, table FsSBR = 2·map(core) (the full-rate grid, Errata C4).
  - Fallback in downsampled mode (Errata C10): an upsample-only frame sends X = X_Low(k, l+2) for all k < 32 through `QmfSynthesis32`, 32 PCM samples per QMF slot (1024 per frame), with the same k′x = 32, M′ = 0, lTemp = 0 bookkeeping as D2. The equal-output-rate fallback is a QMF analysis → synthesis-32 pass at the core rate.
- **Tests:** reference ≤ 1e-5; upsample-only round trip delay 289; end-to-end ≈ 481 (Table 1.27); PCM-level versions of the S2 Errata D2 cases (equal-rate tail with SBR in block 0 and leading AOT 5: 48 kHz, two equal channels, 1024 samples, preroll 2048; leading AOT 5 with an AAC-only first block: SBR-active fallback). Fixtures from fdkaac `-p 5 -s 1` (equal-rate tail, §6.2) and an ASC-patched MP4 for the leading-AOT-5 form.

---

## 6. Test strategy and fixtures

### 6.1 Table generation (S1)

- **`scripts/generate-sbr-tables.py`**, in the style of generate-aac-tables.py: it reads `pdftotext -layout` text, refuses incomplete data, writes `Sbr/SbrTables.g.cs` with an `<auto-generated>` header, and skips page-furniture/watermark lines.
- **Huffman 4.A.79-4.A.88** (spec.txt 56809, 56896, 56988, 57032, 57077, 57128, 57180, 57204, 57230, 57282):
  - rows are `index 0xLEN 0xCODE` with a **hex** length; regex `(\d+)\s+0x([0-9A-Fa-f]+)\s+0x([0-9A-Fa-f]+)`;
  - assert counts 121/121/49/49/63/63/25/25/63/25, contiguity, `code >> len == 0`, prefix-free, Kraft = 1, max ≤ 24 (actual 20).
- **QMF window 4.A.89:** 640 values as printed, never generated by symmetry. Assert the count, |Σc² − 64| < 1e-3, and the symmetry/sign rule. c[639] is printed with one fewer digit; keep it as printed.
- **Noise table 4.A.91:** 512 rows; assert the sequence and mean |V|² ∈ [0.99, 1.01].
- A one-off cross-check against a locally extracted `qmf_window_c640.txt` and `noise_table_v512.txt` (not a test dependency).
- The PS phase extends the same script (8.B.17-8.B.21, Tables 8.25/8.26/8.28, 8.37, 8.40, 8.48) and adds what the unrestricted tool needs (Errata L2/C14): Table 8.36 split configuration (p1143); Table 8.38 34-band prototype filters (p1144); Tables 8.39-8.43 decorrelator vectors, including f_center_34 (Table 8.41) and q(m)/peak-decay (Tables 8.42/8.43, p1152-1153); Tables 8.45/8.46 index maps (p1155, hand-entered with a page citation); Table 8.49 34 → 91 b(k) with the conjugate markers (p1161); Table 8.31 IPD/OPD grid (p1123). Assert Table 8.48 has 71 entries and Table 8.49 has 91, and the conjugate flags are k = 0, 1 (8.48) and k = 9, 10, 11 (8.49).

### 6.2 Tools and fixtures

**Tools available:**
- ffmpeg 6.1.1 (`aac`, `aac_fixed` decoders; native LC encoder only);
- GStreamer `faad` (GPL; external process only, Q7);
- **fdkaac 1.0.0 with an upstream libfdk-aac build** (user-approved test-only black box, never linked into Aibell). Ubuntu's `libfdk-aac2` 2.0.2 has HE removed (`-p 5`/`-p 29` fail with "unsupported profile"). `tests/fixtures/generate-aac-he.sh` therefore takes `AIBELL_FDK_LIB` (the `lib/` of a local `mstorsjo/fdk-aac` CMake build, `-DBUILD_SHARED_LIBS=ON`) and runs `LD_LIBRARY_PATH="$AIBELL_FDK_LIB" fdkaac`, skipping HE fixtures when it is unset. Verified on 2026-12-06 (44.1 kHz input):

  | Command | Container signalling (verified) |
  |---|---|
  | `fdkaac -p 5 -f 2` | ADTS, profile LC, sfIndex 7 (22.05 kHz core): **implicit** SBR |
  | `fdkaac -p 5` (MP4) | ASC `13 90 56 E5 A0`: AOT 2 / 22.05 kHz / ch 2, then 0x2B7, AOT 5, sbrPresent 1, ext 44.1 kHz: **explicit backward-compatible**, dual rate |
  | `fdkaac -p 5 -s 1` (MP4) | ASC `12 10 56 E5 A0`: core 44.1 kHz, ext 44.1 kHz: **equal-rate / downsampled SBR** (Errata D2, S9) |
  | `fdkaac -p 29` (MP4) | ASC `13 88 56 E5 A5 48 80`: mono core, 0x2B7 SBR, then 0x548 psPresent 1: **explicit PS** |
  | `fdkaac -p 29 -f 2` | ADTS, mono-core implicit SBR + PS |
  | `ffmpeg -i x.aac -c copy x.m4a` | MP4 with an ASC copied from ADTS (AOT 2, core rate): **implicit MP4** |

  fdkaac writes no leading-AOT-5/29 (hierarchical) ASC; that form comes from patching the esds ASC of an fdkaac MP4 (S0/S2 tests). `-s` selects downsampled vs dual-rate SBR, not the signalling form. `-G 0/1/2` covers iTunSMPB vs edts+sgpd delay signalling. `ffmpeg -profile:a aac_he` exits 0 but writes LC with a broken ASC, so it is not used.

**Fixture routes:**
1. **Synthetic, `aac-he-synthetic`:** `SbrStreamWriter` and `SbrInjector` on real LC cores, with ffmpeg as the oracle. This route works today (the spike decoded injected SBR at 44.1 kHz).
   - Cover: VARVAR with 5 envelopes, FIXVAR reversal, sinusoids with every l_A case, the H1 CPE, interpol_freq 0, smoothing on/off, every limiter_bands/limiter_gains, alter_scale 0, freq_scale 0, a mid-stream header reset, a bad-CRC type-14 frame (expected: identical decoding plus a counted mismatch, Errata D6), a coupling switch, independent CCE + SBR (decoded, D9), a six-patch header (Errata D9), the Errata D10 range cases, a DRC extension (Errata L3), the fallback-overlap probe, and a known df pattern for seek.
2. **Encoded, `tests/fixtures/generate-aac-he.sh` → `aac-he/`** (fdkaac; Q1 resolved):
   - mirrors generate-aac.sh (`set -euo pipefail`, `command -v` guards, lavfi sweep / tone + pink noise / castanet-like bursts / silence then burst);
   - **2-3 s each** (≈45-65 frames, ~10-20 KB);
   - core 16 / 22.05 / 24 / 32 kHz; mono, stereo, 5.1; ADTS; MP4 `-s 0/1/2` with and without `-G`; a bitrate sweep; HEv2 `-p 29` for PS; the equal-rate/downsampled variant for S9 via `-s 1`; implicit MP4 via ffmpeg `-c copy` remux of the ADTS fixtures.
   - Per `-p 29` fixture, log `PsIidModes`, `PsIccModes`, `PsIpdOpdFrames`, `PsGrid34Frames`, `PsRbFrames`, `PsHeldPhaseEnvelopes` and `PsModeChangeDt`. If the encoder never exercises 34 bands, IPD/OPD, Rb, num_env = 0, VAR borders or mode changes, add a `PsStreamWriter` (ps_data bit writer, 8.B Huffman, p1110-1112 syntax) used with `SbrInjector` to cover them. Every v2 gate compares both channels and asserts `PsFrames > 0` (Errata B.1).
- **Fixture validation:**
  - **Do not trust ffprobe's profile or channel count for v1 vs v2.** ffmpeg probes injected mono v1 ADTS as `HE-AACv2, 2 ch` and decodes it as L == R.
  - Prove the signalling from the MP4 ASC hex (logged) or from our `PsFrames` statistic and id-2 extension ranges.
  - Check the reference rate = 2×core.
  - For a mono core with PS not explicitly off, our decoder also emits 2 channels (D15): assert our L == R bit-exact, compare both channels against the reference, and assert the channel count matches the reference. For explicit PS-off fixtures, expect 1 channel from us and note any reference duplication.
- **References:** ffmpeg `aac` (float) is the primary oracle, stored as gzipped f32le. `aac_fixed` and gst `faad` are for calibration only and are not committed.

### 6.3 Metrics and tolerances

**Alignment:** cross-correlate and **assert** the lag. Measured facts, recorded in the fixtures README:
- ffmpeg ADTS: lag 962 (= 578 + 6·64, Table 1.27), output exactly frames × 2048, no trimming;
- gst faad: drops the first 2048 samples (lag −2048), output (frames−1) × 2048.

A non-constant offset is a bug. The first frame and the edge regions are excluded from every gate.

**Calibration** is delivered in S2, before any gate depends on it:
- pairwise ffmpeg `aac` / `aac_fixed` / faad metrics on every fixture;
- spike results in the HF band: aac vs aac_fixed 75-89 dB; ffmpeg vs faad 64-66 dB.

**Gates:**

| Gate | Bar |
|---|---|
| Core band (below kx·FsSBR/128 minus a 500 Hz guard, linear-phase low-pass on both) | SNR ≥ 50 dB; floor 40 dB only if calibration shows the oracles fall short |
| Full band | ≥ min(50, oracle spread − 6) dB, absolute floor 30 dB; below the floor, stop and investigate |
| Fallback, only if full-band SNR proves not meaningful | per-(QMF band × envelope) energy over aligned 2048-sample blocks: \|ΔdB\| ≤ 1 on ≥ 95% of cells above −60 dBFS, ≤ 3 dB max (mirrors ConformanceTests.cs:128-145), plus log-spectral distance < 1 dB |

Diagnostics are always printed.

**Tool coverage per fixture:** `SbrFrames == frames`, `SbrInvalidFrames == 0`, `SbrCrcErrors == 0` (except the bad-CRC fixture; a diagnostic assertion only, Errata D6), and the claimed frame classes, coupling, sinusoids and resets. Per Errata B.1: verify output rate, channel count and frame length before comparing PCM, and use a non-zero stimulus for HF tests.

**Exact, no oracle:** ASC, Huffman tables, frequency tables, grid, delta decode, dequant, CRC10.

**Tolerance-based, no oracle:** QMF fast vs direct (≤ 1e-5), the round-trip gain (≤ 3e-3), the delay (exact 578).

### 6.4 Seek

- LC: `Seek_LandsOnTheSameSamplesAsPlayingFromTheStart` (Mp4AacTests :83-100) stays bit-exact.
- HE: after the 2-packet pre-roll, compare against continuous decode from the first frame at or after the seek target that carries a usable SBR header (bs_header_flag = 1, table derivation passes) and has `bs_df_env[ch][0] == 0 && bs_df_noise[ch][0] == 0` on every channel. Earlier frames may legitimately be upsample-only: `Reset()` invalidates E′/Q′, and a df=1 frame without history disables HF until the next usable header (plan D2/D10, Errata D7). The writer emits a header plus df=0 at a known frame, so this is deterministic.
  - Core band ≥ 50 dB.
  - HF per-envelope energy within ±1 dB. indexNoise differs by design, so there is no sample equality.

---

## 7. PS readiness

**Seams built in v1:**
1. `ProduceX` is separate from synthesis.
2. Synthesis banks are indexed by output channel. A dual-mono single SCE (D15) already owns two `QmfSynthesis64` instances fed the same X every frame, so PS activation (8.A.3 p1165: two synthesis banks after PS; 8.6.4.7 p1163) has no cold-start transient on R. Mapping: output channel oc → (element, X source); dual mono → element 0's X for both; active PS → X_L / X_R.
3. X_Low slots 34..39 for k<5 stay readable after HF generation (Xinput equation p1165; p1166; Errata C14 "six low-band lookahead samples support the centered hybrid FIR").
4. kx, M, numQMFSlots and a `PsActive` state are exposed (kx and M from the current SBR frame). The PS grid length is a separate `PsSlots` constant (32), never derived from SBR's numTimeSlots·RATE (30 at N = 960; Errata D13 future note in §1.1 D13).
5. The extension loop dispatches by id and records ranges.
6. `OutputChannels` is decoupled from `decodedChannels` and lives only in `Resolve`; it is already 2 for eligible mono SBR in v1 (D15).
7. A DRC slot follows PS (DRC not applied, Errata L3).
8. The soft bounded reader is reusable.

**P1 `feat/ps-parse`:**
- generate 8.B.17-8.B.21 and the tables in §6.1;
- parse `ps_data` (Tables 8.9-8.14, p1110-1112) from id-2 ranges **only when the core configuration is a single SCE (chCfg 1, the eligible SCE)** and psPresentFlag ≠ 0 (Errata C1; 1.6.6.2 p70). A CPE id 2, an id 2 inside an SCE's SBR in a multichannel configuration, and any id 2 under psPresentFlag = 0 are skipped and counted (`PsIgnoredPayloads`);
- extension budget (Errata C2): after ps_data (id 2) is parsed and num_bits_left reduced by the bits it read, the loop continues while num_bits_left > 7. Any outer bs_extension_id 0, 1 or 3 (reserved, Table 4.112 p590) consumes **all** remaining num_bits_left of that bs_extended_data budget and ends the loop. A second id 2 in the same budget is parsed like the first (record the choice in a comment). Unknown `ps_extension_id`s consume the rest; ps_extension_id 0 carries IPD/OPD;
- header persistence: a headerless payload uses the saved enable_iid/iid_mode/enable_icc/icc_mode/**enable_ext**; enable_ipdopd is per frame inside extension id 0 (Table 8.10; p1110-1111, p1122 Table 8.30);
- per-family modes (Errata Table 11 / §11.1; p1120 Table 8.24, p1121 Tables 8.27/8.28, p1123 Table 8.31):
  - iid_mode sets nr_iid_par {10, 20, 34, 10, 20, 34}, nr_ipdopd_par {5, 11, 17, 5, 11, 17} and the grid (coarse −7..7 for 0-2, fine −15..15 for 3-5);
  - icc_mode sets nr_icc_par {10, 20, 34} ×2, ICC indices 0..7 (0 = ρ 1), and Ra (0-2) / Rb (3-5);
  - IID index 0 = 0 dB; IPD/OPD index k = k·π/4;
  - modes 6/7 are reserved; the errata is silent. Proposal: the ps_data is invalid → absent-payload handling plus `PsInvalidFrames[ReservedMode]`;
- borders (Errata §12.1 / Table 12): num_env per Table 8.29 (p1122: fixed {0, 1, 2, 4}, variable {1, 2, 3, 4}); FIX_BORDERS n_e = floor(32·(e+1)/num_env) − 1 (p1156); VAR_BORDERS the 5-bit border_position values. **Equal consecutive endpoints are accepted** (empty mixing region, `PsEqualBorders`); **decreasing endpoints are rejected** (`PsInvalidFrames[DecreasingBorder]`). The errata does not say what a rejected ps_data does. Proposal: treat it as an absent payload (Errata D15 hold), keep header state from the last valid header, and count it;
- tail coverage (Errata C13): the envelope list always ends at slot numQMFSlots − 1 = 31. If the last explicit VAR border is < 31, append a synthetic envelope at 31 carrying the last envelope's indices. If num_env = 0, append one synthetic envelope at 31 carrying the preceding frame's final indices for enabled families, or defaults (index 0) when there is no prior value. Families disabled in this payload reset to defaults: IID 0 dB, ICC ρ = 1, IPD = OPD = 0 (Tables 8.50-8.52; Table 8.24/8.27 notes; p1123). The synthetic envelope goes through the same mixing and phase path (Errata D16). Without phase this equals the ISO region-2 hold (special case b, p1162). Counted in `PsSyntheticTailEnvelopes`;
- dt/df decoding (p1123-1125), **Errata D12 departure**: do not reject iid_dt[0]/icc_dt[0]/ipd_dt[0]/opd_dt[0] = 1 after a mode change; decode in the signalled direction. Time prediction uses the previous envelope's stored index at the same position b (for e = 0, the previous frame's final envelope). Persistent stored-index arrays per family at maximum width (IID/ICC 34, IPD/OPD 17). Range checks still apply to decoded IID (current iid_mode grid) and ICC (0..7); IPD/OPD wrap mod 8. Accept enable_ipdopd = 1 with enable_iid = 0. Counters `PsModeChangeDt` (p1122-1123 "shall have the value 0") and `PsIpdWithoutIid` (p1123 "shall not be set to %1"). Gaps the errata leaves, as proposals to verify by probe: (a) stored positions beyond the previous band count retain the last written value (initially 0); (b) a range failure makes the ps_data invalid → Errata-D15-style hold, counted; (c) nr_ipdopd_par when IID was never enabled comes from the saved iid_mode (initial 0 → 5 bands);
- activation: the first ps_data with enable_ps_header = 1 that parses validly (Errata D15 "once a valid PS header has activated PS"). Because the examined parser does no dt/mode-change rejection (Errata D12), the ISO start-up condition (8.6.5.1 p1164: all enabled families df, and num_env > 0) is **not** additionally required; `PsStartupRuleBypass` counts activations where it was not met. Interpretation, to confirm with a probe (a synthetic first header frame using iid_dt = 1 against the black-box oracle). Until activation the output stays dual mono (D15).

**P2 `feat/ps-unrestricted`** (8.6.4, 8.A.3 p1165-1166; **unrestricted tool, Errata L2**; may split into P2a: 20/34 hybrid, decorrelator, Ra/Rb, interpolation and P2b: IPD/OPD). The 8.A.4 baseline (p1166-1167: IPD/OPD forced to 0, 34→20 downmap of every frame, Ra always) is **not** implemented; doc note that the ISO baseline remains a legal level-specific variant (errata Table 1 "preserve the ISO distinction").
- order (Errata C14; 8.A.3): one hybrid analysis on the mono Xinput (X slots 0..31, then X_Low(k, l+2) for k < 5 at l = 32..37, p1165) → decorrelate the mono hybrid signal → map cue indices to the stereo grid → 2×2 mixing per hybrid band → collapse the hybrid splits by adders (8.6.4.7) → two `QmfSynthesis64`. **No delay is added:** the centred 13-tap FIR uses SBR's 6-slot look-ahead (8.A.3 "does not introduce any algorithmic delay");
  - 20-band: QMF 0..2 split 8/2/2 (Table 8.37, Fig 8.20 p1145): Type A outputs G2+G5 → s4 and G3+G4 → s5, G6/G7 → s0/s1, QMF1's outputs reversed (G0 → s7, G1 → s6); 6 + 2 + 2 + 61 = **71**;
  - 34-band: QMF 0..4 split 12/8/4/4/4 (Table 8.36, Table 8.38, Fig 8.22) → 32 + 59 = **91**;
  - keep a 12-sample QMF history for bands 0..4 regardless of the active grid, so an instantaneous grid switch (Table 8.47) needs no input refill;
- stereo-band count per Table 8.44 (p1154): 34 bands / 91 hybrid if either *enabled* IID or ICC has 34 parameters (iid_mode or icc_mode ∈ {2, 5}); otherwise 20 / 71. A disabled family counts as 20; if both are disabled, the previous frame's count is kept. Parameters with fewer bands are up-mapped 10 → 20 → 34 by Table 8.45 (p1155) on integer indices before dequantization (ANSI-C truncation toward zero = C# int `/`). Table 8.46 (34 → 20) is used only for a 34 → 20 grid change and IPD/OPD count mapping, never as a baseline downmix;
- decorrelator: all-pass, delay and transient reduction per grid (p1149-1152; Tables 8.39-8.43). 10/20-band: all-pass k < 30, delay 14 for 30 ≤ k < 42, delay 1 above, DECAY_CUTOFF 10. 34-band: all-pass k < 50, delay 14 for 50 ≤ k < 62, delay 1 above, DECAY_CUTOFF 32 (p1150-1151);
- mixing: Ra for icc_mode 0-2 and Rb for icc_mode 3-5 (Table 8.27 p1121), from icc_mode independent of iid_mode; IID grid coarse (Table 8.25) for iid_mode 0-2, fine (Table 8.26) for 3-5. Rb per p1158 (ρ clamp 0.05, α modulo correction, μ, γ) — implement from the image; the text extraction is wrong there. One coefficient set per stereo band, mapped to hybrid bands by b(k) with conjugation at the starred k; coded indices mapped (Tables 8.45/8.46) before dequantization. IPD/OPD smoothing per p1159 (weights 1/4 (e−1), 1/2 (e), 1 (e+1));
- **interpolation (Errata C15 departure from printed special case (a), p1162):** the previous frame's final endpoint sits at slot n_{−1} = −1 and every region uses the general formula H(n) = H(n_e) + (n − n_e)·(H(n_{e+1}) − H(n_e))/(n_{e+1} − n_e); the first region is H(n) = H(−1) + (n+1)·(H(n_0) − H(−1))/(n_0 + 1) for n = 0..n_0. ISO-distinction doc note (the printed form uses n/n_0 for n = 0..n_0−1). A zero-width region (n_{e+1} == n_e) processes no slots and takes the new endpoint as the next start (also avoids the printed form's n_0 = 0 divide-by-zero);
- **initial matrix (Errata D14):** a fresh or cleared PS instance stores H11..H22(k, n_{−1}) = 0, not the default-cue matrix of 8.6.4.4 (p1148); the first active frame ramps from zero, then the previous final endpoint seeds the next first region. This agrees with the p1162 note ("for the first stereo frame Hxx(k,n−1) is initialized to zero"); record the 8.6.4.4 vs 8.6.4.6.4 inconsistency in the doc. A PS start after dual-mono frames also begins from zero (inferred from "fresh instance"; confirm with an oracle probe). `PsActivations` counts it;
- **grid change (Errata C15; Table 8.47 p1156):** on 20 → 34 map the previous final h11/h12/h21/h22(b) to 34 bands by Table 8.45 (h substituted for idx); on 34 → 20 by Table 8.46 (real/complex averaging, not integer). Then rebuild H(k, n_{−1}) through the 8.6.4.6.3 equations on the new hybrid grid, reset the IPD/OPD smoothing state (ipd/opd at n_{e−1} and n_e = 0), zero all decorrelator state, switch the hybrid resolution instantly, and count `PsGridChanges`;
- **held phase (Errata D16 departure):** for num_env = 0 with enable_ipdopd = 1, do not copy the previous H at numQMFSlots−1 over the whole frame (8.6.4.6.5 p1162-1163); copy the previous final indices into a synthetic envelope at endpoint 31 and evaluate it like a transmitted envelope, including the IPD/OPD smoothing (opd(e−1) ← opd(e) ← held value). With enable_ipdopd = 0 the result equals the ISO rule, so one code path serves both. Persistent per-band state: ipd/opd at the last two endpoints for 17 phase bands, zeroed on a fresh instance and on a grid change. `PsHeldPhaseEnvelopes`;
- **omitted ps_data (Errata D15 departure):** once a valid PS header has activated PS, a frame with no ps_data (id 2 absent, or the SBR frame upsample-only/invalid) does **not** deactivate PS and does **not** reset the decorrelator; stereo processing continues with the retained configuration as a no-new-envelope frame (indices held per Errata C13/D16, using the saved enable flags). `PsAbsentFrames`. ISO note: 8.A.3 (p1166) requires a full decorrelator reset, and 8.A.1 (p1165) maps to dual mono when no ps_data is available. The errata is silent on what clears the active state. Proposal: `Reset()`/seek and an sfIndex/chCfg change clear PS (back to dual mono, H zeroed per Errata D14); `Conceal` keeps PS active and runs as an absent-payload frame (consistent with plan D11);
- per-frame partial reset (Errata C14; 8.A.3 p1166): zero the decorrelator states d_k, s_k for kmax ≤ k < NR_BANDS (hybrid index; 71 or 91), kmax = kx + M + 7 for the 10/20-band grid and **kx + M + 27 for the 34-band grid**;
- inspector "HE-AAC v2"; restore the HLS rank of 40.29.

**PS tests:**
- a direct-form hybrid oracle and round trip; hybrid band count 71 (20-band) and 91 (34-band); a QMF band-0 tone appears in the expected s_k per Tables 8.48/8.49; decorrelator impulse response vs the closed form;
- **PS adds zero delay (Errata C14):** an HEv2 fixture with active PS has the same cross-correlation lag vs ffmpeg as the SBR-only path (962 for ADTS, §6.3), and the PS output lag equals the dual-mono lag of the same stream with id 2 stripped;
- partial reset: 34-band grid with kx + M = 40 → states for k ≥ 67 are zero after every frame;
- Ra vs hand-computed values; Rb vs hand-computed values (p1158), including ρ < 0.05 clamped and c = 1 → α = π/4; neutral-cue identity: Ra with IID index 0 and ICC index 0 gives h11 = h12 = 1, h21 = h22 = 0;
- **grid selection (Errata L2):** (iid_mode 0 [10], icc_mode 2 [34]) → 34 / 91; (iid_mode 1 [20], ICC disabled) → 20 / 71; (iid_mode 5 [34], icc_mode 0) → 34; both disabled after a 34-band frame → 34 kept; icc_mode 3 with iid_mode 1 → Rb; icc_mode 0 with iid_mode 4 → Ra plus the fine IID grid;
- **Errata §11.1 example:** "adding 3 to phase index 6 gives index 1" ((6 + 3) mod 8 = 1, dt or df), "while an IID index of 6 with delta +3 exceeds the coarse range" (iid_mode 0-2: 9 > 7 → range failure, counted); the same delta under a fine mode → 9 accepted;
- **Errata D12:** (1) conforming: IID mode 1 → 4 with iid_dt[0] = 0 and ipd_dt[0] = opd_dt[0] = 0 → decodes, `PsModeChangeDt == 0`; (2) the same change with iid_dt[0] = 1 → accepted, iid_par[0][b] = stored_prev[b] + delta for b = 0..19, range-checked against ±15, `PsModeChangeDt == 1`; (3) enable_iid = 0 with enable_ipdopd = 1 → parsed and applied, `PsIpdWithoutIid == 1`;
- **borders (Errata §12.1 / Table 12):** fixed endpoints for 32 slots: num_env 1 → [31]; 2 → [15, 31]; 4 → [7, 15, 23, 31]; num_env_idx 0 with frame_class 0 → 0 envelopes; variable [5, 5, 20] → accepted, `PsEqualBorders` = 1; variable [20, 5] → rejected, no throw;
- **Errata C13 (our derived cases):** (1) VAR, num_env 1, border 10, no phase → slots 11..31 use exactly the endpoint-10 matrix; (2) the same with IPD/OPD → the synthetic envelope at 31 advances the phase history (one smoothing step observable at slot 31); (3) num_env = 0 with enable_iid = 1 after a frame with nonzero IID → held; with enable_iid = 0 → IID indices 0; (4) num_env = 0 in the first PS frame → defaults;
- **Errata C15 interpolation:** "A real coefficient rising from 0.5 at slot −1 to 1.5 at slot 3 takes the values 0.75, 1.00, 1.25 and 1.50 in slots 0–3": H(−1) = 0.5, n_0 = 3, H(n_0) = 1.5 → [0.75, 1.00, 1.25, 1.50] (1e-7). Zero-width region: VAR borders [10, 10, 31] → no throw, no NaN, `PsEqualBorders` = 1; slot 10 equals the first endpoint's (e = 0) matrix; slots 11..31 interpolate from the second endpoint (e = 1) to the third (e = 2), i.e. H(n) = H(n_1) + (n − 10)·(H(n_2) − H(n_1))/21. If the black-box probe shows the later endpoint overwriting slot 10, change §7 P2 and this test together;
- **Errata C15 grid change:** Table 8.45 row idx1 = (h0 + h1)/2 and Table 8.46 idx18 = (h28 + h29 + h30 + h31)/4 on known coefficient vectors; after a change, decorrelator buffers and phase history are all zero;
- **Errata D14 (our derivation; the errata gives the scenario "starts with active PS and nonzero mono QMF energy"):** fresh instance, PS header in the first frame, Ra, IID 0, ICC 0, no IPD/OPD, FIX_BORDERS num_env = 1 (endpoint 31), nonzero mono s_k(n); endpoint matrix h11 = h12 = 1, h21 = h22 = 0. Frame 1: l_k(n) = r_k(n) = s_k(n)·(n+1)/32 for n = 0..31; frame 2 with the same cues: l = r = s exactly. Assert `PsFrames` > 0 (Errata B.1). The ISO default-init reading would give l = s in frame 1;
- **Errata D15:** with `SbrInjector`, strip the id-2 extension from frames N and N+1 of an active HEv2 stream with non-neutral cues, then restore it: `PsActive` stays true, `PsAbsentFrames == 2`, L ≠ R in N..N+1, decorrelator delay lines not zeroed (decorrelated-path energy continuous across N, no dip to the dry signal). Before any PS header: dual mono (`PsFrames == 0`, L == R). After `Reset()`: dual mono until the next PS header;
- **Errata D16 phase smoothing:** weights 1, 1/2, 1/4 newest to oldest on unit phasors; OPD history [0, 0], then an envelope with OPD index 2 (π/2) and IPD 0 → φ1 = arg(0.75 + j) ≈ 53.13°; the next frame has num_env = 0 (held, phase enabled) → φ1 = arg(0.25 + 1.5j) ≈ 80.54°, where the ISO hold would keep 53.13°. Tolerance 0.01°; φ2 = φ_opd − φ_ipd equals φ1 here;
- **Errata C2 budget:** [id 2 ps_data][id 1 + junk] → PS parsed, the junk consumed, closure exact;
- v2 fixtures (§6.2): L/R gate on both channels, per-band ICLD within ±1 dB, `PsFrames > 0`.

---

## 8. Risks

| # | Risk | Mitigation |
|---|---|---|
| R1 | Encoder coverage | fdkaac (Q1 resolved) plus the injector + ffmpeg route; `PsStreamWriter` for PS tools fdkaac does not exercise; optional `AIBELL_AAC_VECTORS` |
| R2 | ±1 vs 16-bit scale puts the HF about 90 dB off | One scale site; the S1 bare-bank and S2 processor scale tests; the S5 band-energy test |
| R3 | Garbled formulas in spec.txt | Implement from PDF images; review against them; machine-checked tables |
| R4 | goalSb "Fs" reading | Resolved by errata §6.2 (goal border 64 at FsSBR 32 kHz); covered by the S3 Table 7 unit test |
| R5 | Spec ambiguities (amp_res scope H1, first-frame history H3, coupling switch, leftover FIL bytes, unbounded ps_extension loop, first-fallback overlap, ownerless-fill latch, PS gaps left by the errata) | Errata clarifications where they exist (§1.2); D10 policies; S5/S7 and PS probes; outcomes recorded in code comments |
| R6 | Late implicit SBR (radio joined mid-stream, muxer quirk) stays low-passed | Errata D4 first-frame lock (compatibility behaviour, user decision); counted in `SbrIgnoredFills`; Q4 resolved |
| R7 | HQ SBR costs 2-3× decode time (double adjuster) | Measure in S6; φ/α only for k<k0; optimisation later, gated by the same oracle |
| R8 | HE MP4 edit-list/delay conventions (iTunSMPB vs elst, 962 delay) | Measure per encoder mode; TotalFrames = ffprobe; never hard-code |
| R9 | HE seek is not bit-exact | Tolerance tests (§6.4); LC stays exact |
| R10 | Inspector, HLS and curated-list changes affect radio selection | Re-validate with RadioCheck before editing curated-stations.json |
| R11 | Memory (~145 KB per channel, ~1.2 MB for 7.1; +~145 KB per independent CCE with SBR; +1 synthesis bank for dual mono) | Allocated only at latch |
| R12 | Clean-room discipline | Spec citations everywhere; tools as processes only; tables from spec text |
| R13 | LATM/LOAS unsupported (TransportStreamDemuxer.cs:214) | Out of scope (Q8); future notes for Errata D1-LATM, C16 and D17 in §1; `Parse(data, int? bitLength)` keeps the Errata D1 search reusable |
| R16 | Departures make conformance reports ambiguous | Each adopted departure has a named statistic or doc note (§1.2; errata Table 1) |
| R14 | Oracle self-consistency: the writer and parser share one reading of the syntax | ffmpeg energy check of every writer stream from S2; the syntactic closure test |
| R15 | ffprobe misreports mono v1 as v2 | Signalling proven from the ASC or our statistics, never from ffprobe |

---

## 9. Open questions for the user

Behaviours that neither the spec nor the errata settle are listed in [he-aac-spec-gaps.md](he-aac-spec-gaps.md) (G1-G27 for the companion document, G28-G31 measured by us). Slices that touch them keep the plan default until that document answers them.

1. ~~**Encoder.**~~ **Resolved:** fdkaac plus a local upstream libfdk-aac build (`AIBELL_FDK_LIB`), verified recipe in §6.2.
2. ~~**Output-rate policy (D1/D4).**~~ **Resolved** by the errata policy: look-ahead with the first-frame lock (Errata D4), no flip back, Fo = 2Fc with no level cap (Errata D5), downsampled when ext < 2·Fc (Errata D5; equal-rate tails deferred per Errata D2), so S9 is required. "L2-4 behaviour" is rejected.
3. ~~**PS channel count (D15).**~~ **Resolved:** 2 equal channels for mono SBR with PS not explicitly off, from v1 (Errata C1, user decision). The PS phase implements the unrestricted tool (Errata L2, user decision); P3 is folded into P2.
4. ~~**Late implicit SBR (R6).**~~ **Resolved:** late implicit SBR after the first frame is ignored (user decision, Errata D4). No re-prime in AacPcmSource; counted in `SbrIgnoredFills`; the stream plays as LC at the core rate.
5. **Gating and HLS:** keep `Reject` as the default until S8? After enabling, should HLS rank 40.5 equal to LC (bitrate decides) or keep it last, and keep 40.29 last until PS ships?
6. **Docs location:** `docs/modernization/` does not exist yet (this plan would be its first file), and `aac-decoder.md` (AacDecoder.cs:39) is missing. Put the design notes (D1-D16, the §1.2 errata departures, measured delays, tolerance calibration) in `docs/modernization/aac-he.md` and fix the reference?
7. **faad2 as a calibration oracle:** OK to run it (GPL) via GStreamer as an external process only, never linked, with its outputs not committed?
8. **Scope:** mostly resolved. Independent CCE + SBR is decoded, not refused (D9, Errata C2 Table 5). A damaged SBR frame takes the QMF fallback and stays there until the next usable header; envelopes are not repeated (D10, Errata D7/C10). LATM/LOAS and 960-sample framing stay out of scope (user decision) with future notes (Errata D1-LATM, C16, D13, D17, Table 4 960 rows). Still open: confirm ER/scalable cores stay out of scope, and that Errata D18 (in-band PCE, plan D16) stays a recorded future LC slice.
9. **Errata gaps (decide by black-box probe or by the user):** (a) ownerless type 13/14 FIL: default decided by errata wording (only an associated payload latches; Errata D4/D2, Table 5), the §4.3 black-box probe confirms. Must the first payload's header be valid ("usable")? (b) Does an adopted Errata-D18 PCE layout change clear the SBR latch, reopen Errata-D4 detection, and change OutputChannels / C1 eligibility? (c) The PS-phase proposals in §7 (reserved modes, rejected ps_data, what clears `PsActive`, stored positions beyond the previous band count).
