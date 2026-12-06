# HE-AAC: behaviours not settled by ISO/IEC 14496-3:2009 or the errata

> **Status (answered).** Questions G1-G31 are answered in `HE-AAC-Behavior-and-SBR-Plan-Review.md` (user-supplied, kept outside the repo; a prose behaviour description with no code), cited as "Review Gn". The answers are folded into [he-aac-sbr-plan.md](he-aac-sbr-plan.md): §1.3 maps every question to its plan handling, and §1.4 lists the resulting Aibell policy choices, pending user confirmation. Corrections to this document from the review pass: in G20 the discriminator values are wrong. Coarse IID index 5 is **14 dB** (Table 8.25) and fine index 5 is **10 dB** (Table 8.26), not 16 dB and 8 dB. G28 is answered by Review G1/G28 (the dual-rate fixture is consistent at T = 22050, P excludes d, and the −1 AU roll distance is separate from d). G29's ffmpeg measurements are kept as regression inputs labelled "ffmpeg behaviour, not Aibell's target" (Review G29). The text below is unchanged.

## Purpose

This document lists the decoder behaviours that the Aibell clean-room HE-AAC (SBR/PS) decoder needs but that neither ISO/IEC 14496-3:2009 nor the user-supplied "HE-AAC Technical Errata and Implementation Notes" settles. It is the input for a companion behaviour document written in the same style as the errata, that is, as observable outcomes of the examined decoder. Every question is behavioural: given this input, what PCM, rate, channel count, sample count or state does the decoder produce? None of them asks how any implementation is coded.

Items that the spec or the errata already settle are left out on purpose. That includes ASC tail lookup, the first-frame lock rule itself, implicit PS two-channel output, 962/481 delay ownership (Table 1.27), elst units (ISO/IEC 14496-12), ADTS output length, multi-RDB ADTS locking on block 0, the 8.6.5.1 start conditions as written, PS eligibility of multi-element layouts, and IPD/OPD disable/re-enable.

## Conventions

- **Ids.** Gaps are numbered G1, G2, and so on. Part A holds the questions for the companion document, ordered by severity (High, Medium, Low). Part B holds items we will settle ourselves by black-box measurement.
- **Spec citations.** These use the line numbers of the text extraction (`spec.txt`), which can be checked, plus the physical PDF page ("p") of ISO14496-3-2009.pdf. A page marked "~" is interpolated from the line-to-page index and may be off by one. Where a page could not be pinned down, only the line is given.
- **Errata citations.** These use the errata entry id (D1, C7, ...) and its **printed** page number.
- **Symbols.** Fc is the core sampling rate and Fo the output rate (2Fc dual-rate, Fc downsampled). d is the decoder SBR delay from Table 1.27: 962 output samples dual-rate, 481 downsampled.
- **ffmpeg observations.** "ffmpeg observed" means a black-box result from the ffmpeg native `aac`/`aac_fixed` decoders. It is recorded as one decoder's behaviour, not as the answer. The errata's examined decoder is known to differ from ffmpeg in places: ffmpeg reconfigures mid-stream instead of locking, and it drops failed AUs.
- **"QMF path".** This means the errata D7/C10 fallback: low band only at the negotiated rate, crossover 32.

---

# Part A: Questions for the companion document

## Severity: High

### G1. Container trim for HE-AAC in MP4: what the player presents (iTunSMPB, elst, stts, timescale)

**Spec and errata.** 14496-3 covers only the decoder side. Under §1.6.7.1, every AU yields one composition unit (spec.txt 4864-4870, ~p71). Under §1.6.7.2 and Table 1.27, the CTS applies to output sample n = 963 dual-rate or 482 downsampled, so the container timeline is the core-compatible one and the decoder or systems layer removes d (spec.txt 4874-4915, p71). The spec has no text on iTunSMPB, gapless metadata, priming or padding. A grep for iTunSMPB, gapless, priming, edit list and elst finds nothing. ISO/IEC 14496-12 gives the elst/stts units, but nothing says which mdhd timescale an SBR track should use (Fc or Fo) or what stts delta it should use (1024 or 2048). On the errata side, L1 (§3.3, p5) says only that preroll is "a seek hint". C16 (§14.1, p16) says only that container metadata cannot identify the first header-dependent frame. There is no trim rule.

**What is open.** iTunSMPB is an Apple convention outside ISO. Open points: whether its P/Q/L fields are in mdhd-timescale units scaled to Fo or in Fo units; whether P already includes d; whether the end padding is applied; and which source wins when elst and iTunSMPB disagree. Real files use mixed conventions. fdkaac writes mdhd = Fc, stts delta 1024 and core-unit iTunSMPB. `t_aac_he.m4a` has mdhd = Fo (44100) with stts delta 1024 and elst media_time 1024, which is inconsistent with 2048-sample output.

**Why it matters.** This is high severity for gapless playback, duration and seek targets. Picking the wrong unit trims about 2x too much or too little. Leaving out d gives a 22 ms offset at the start of every track. ffmpeg observed, with an fdkaac `-p 5 -s 0` 1 s, 44.1 kHz burst at input sample 22050, P=2048, L=22050 (core units):
- iTunSMPB only: 49152 samples out and burst +3008 late. ffmpeg trimmed P at the output rate rather than 2P, and did not trim the end.
- elst: 45056 samples out and burst +960 late.
- Downsampled: burst +481 late.

The burst lands at the input position only with 2P+962 (dual) or P+481 (downsampled). So fdkaac's P is encoder priming in core units and excludes d. ffmpeg's iTunSMPB and elst paths disagree with each other.

**Questions.** The reference player is Apple CoreAudio/Music, or whichever player the companion document adopts as the target. Answer for an MP4 with AOT 5 or AOT 29 (explicit) and for implicit SBR (ASC says AAC-LC):
1. **iTunSMPB only (P, Q, L), mdhd = Fc, stts delta 1024.**
   - Which output samples are presented: [k·P + d, k·P + d + k·L) with k = Fo/timescale? Or are P/Q/L taken as Fo units? Or does P already include d?
   - Worked example: a 1 s 44.1 kHz input, dual-rate, P=2048, L=22050. Is the output exactly 44100 samples with input sample 0 at output index 0, i.e. 4096+962 leading samples dropped?
   - Is the end padding Q applied?
2. **elst media_time M (mdhd = Fc).**
   - Is the start trim M·Fo/Fc output samples plus d, or does the player assume M already contains d?
   - Is segment_duration (movie timescale) applied exactly as the end trim?
3. **mdhd = Fo with stts delta 1024** (the inconsistent `t_aac_he.m4a` style). Is the presented duration taken from stts ticks or from decoded AUs × 2048? Is elst M read as Fo samples?
4. **mdhd = Fo with stts delta 2048 plus elst.** Is the end trim from segment_duration applied sample-exactly?
5. **Precedence.** When elst and iTunSMPB are both present and imply different start or length, which one wins, and is d still added on top?
6. **Fragmented MP4.** Do tfdt and trun sample_duration follow the same rule as stts?
7. **Mode alignment.** When the same file is decoded core-only (SBR ignored, output Fc), is the trim scaled to Fc so that the two modes stay time-aligned, given that the core-only path has no d?
8. **Other encoders.** For iTunSMPB files from encoders other than fdkaac (Apple, Nero), are P/E/L in timescale or output units, and does P include d? A per-encoder table is welcome.

Part B item G28 records the fdkaac and ffmpeg facts.

### G2. Output for an access unit whose core decode fails while SBR/PS is active

**Spec and errata.** §1.6.7.1 (spec.txt 4866-4872, ~p71) says every AU "shall result in a corresponding composition unit", start-up and shut-down included. Errata Table 4 (p5) fixes that unit at 2048/1024 (or 1920/960). The spec puts AAC concealment out of scope: spec.txt 47152 (RVLC sf_concealment) and 58365 (LTP). The CRC text at spec.txt 7325-7327 says concealment "may be applied". Annex 1.B covers CELP/HVXC only. The SBR CRC (bs_sbr_crc_bits, spec.txt 40457) has no mismatch action. Errata D6 (p6) says the SBR CRC is not verified. D7 (p6) covers missing or failed SBR data only inside an AU whose core decoded.

**What is open.** Nothing covers an AU that fails in the core (raw_data_block error, or truncation) before or after the SBR FIL is reached. Open points: how many samples are emitted, what they contain, and what happens to MDCT/QMF/SBR/PS history.

**Why it matters.** High severity. It decides the sample count and A/V sync after any bit error, gapless offsets after the error, and clicks or HF bursts on recovery. ffmpeg observed with a 46-frame 44.1 kHz stereo fdkaac HE-AAC ADTS stream:
- Garbage payload in frame 20 or frame 10: exactly one 2048-sample frame missing. Nothing is emitted, which contradicts the one-CU-per-AU rule.
- Frame truncated mid-stream to a third: two frames lost while resyncing.
- Final frame truncated: that frame dropped.
- After a drop, the next frame differs from the clean decode (error ~0.17 against a 0.088 peak). The output is bit-identical again from the third frame.

**Questions.** Use HE-AAC v1 and v2, dual-rate (Fc 24 kHz, Fo 48 kHz) and downsampled, ADTS and raw AUs, with SBR/PS steady for several frames. Make AU k fail in each of these ways:
- (i) reserved element id 7 after the first SCE/CPE;
- (ii) Huffman or section data running past the AU end;
- (iii) global_gain or a scalefactor out of range;
- (iv) a rejected prediction or window flag;
- (v) the AU truncated to a third mid-stream;
- (vi) the final AU truncated at EOF.

Then answer:
1. How many samples per channel are emitted for AU k: 0, one full frame (2048/1024/1920/960), or something else? Are the rate and channel count unchanged (does PS stereo stay at 2 channels)?
2. If samples are emitted, are they exact zeros, a faded or repeated copy of AU k-1, the overlap/QMF tail of AU k-1 with zero new spectrum through the SBR/PS path, or something else?
3. Does the answer depend on where the error is? Compare: an element decoded fully before a failing second element; an error before any element completes; an error before vs after the SBR FIL. Is a partly decoded AU ever emitted?
4. On AU k+1:
   - Are SBR and PS still active with the last SBR header and PS configuration, or does the decoder wait for a new header (D7-style)?
   - Do time-differential envelope, noise and PS deltas in AU k+1 use AU k-1 as reference?
   - Is AU k+1 bit-identical to the clean decode (state kept)? If not, after how many frames does it converge?
5. Does an SBR-only failure (core fine) behave differently, i.e. is D7's QMF path used for that frame only?
6. In ADTS, after a short frame or a frame_length pointing past the data, how many following valid frames are lost before resync?

### G3. Implicit lock when the first AU fails to decode, or when decoding starts after a seek

**Spec and errata.** §1.6.5.3 (spec.txt 4571-4610, ~p66) allows checking for SBR "prior to decoding" or assuming 2Fc, without scoping either. Errata D4 (§3.1, p4-5) says "Once an audio frame locks the current configuration, a first implicit occurrence is ignored" and "Reconfiguration is a separate event and can reopen detection". Annex A Table 14 (p17) covers an AAC-only first block and a usable-SBR first block. It has no undecodable first block and no seek case.

**What is open.** Two things are open. First, whether a first AU that fails to decode counts as the locking frame. Second, whether a seek or flush reopens detection or keeps an existing lock.

**Why it matters.** High severity. One unlucky first frame (a broadcast tune-in, a TS join with damaged data) sets Fo = Fc or Fo = 2Fc, and mono or stereo, for the whole stream. For seeks, the output rate could depend on the seek position. ffmpeg observed: with 1-2 corrupt leading AUs it emits nothing for them and settles on 44.1 kHz stereo (SBR+PS) from the first good AU. Its frame pts keep the gap. ffmpeg does not lock at all, though, so this does not show what a locking decoder does.

**Questions.** Setup: implicit signalling (ASC AOT 2 with no tail, or ADTS), 24 kHz or 22.05 kHz mono core. Later AUs carry a usable SBR header, and PS where stated. Run each case in ADTS and in MP4.
1. **AU 0 fails at the AAC layer** (bad element id, Huffman or section overrun, wrong ADTS CRC if the CRC is checked, truncation), and AU 1 carries SBR (and PS).
   - Is the output from AU 1 at 2Fc and 2 channels, or Fc mono, with SBR then ignored for the rest of the stream?
   - Does the failed AU consume the lock?
2. **AUs 0 and 1 both fail**, and SBR first appears in AU 2. Same questions.
3. **AU 0's core decodes, but its SBR payload is unusable** (header-dependent data before any header, or a header whose table derivation fails), and AU 1 has valid SBR.
   - Does AU 0 lock 2Fc with the D7 QMF path?
   - Or does it lock Fc, so that AU 1's SBR is ignored?
4. **Output for the failed AUs.**
   - Is anything emitted for them, and if so how many samples, at which rate?
   - Are they counted in the sample position and the latency/preroll figures, so that the first good AU starts at output index 0 or at k·N?
5. **Seek or flush; the first decoded AU after it is packet n.**
   - Case A: packet 0 is AAC-only and packet n carries SBR.
   - Case B: packet 0 carries SBR and packet n is AAC-only.
   - When a file is opened with an immediate seek, is the rate decided by packet n?
   - If the stream was already locked before a seek, does the seek keep the lock or reopen detection?
6. **TS or ADTS join after a partial PES.** Does the first *parsed* frame decide, or the first *successfully decoded* one?
7. Does a failed first call leave any state that a later flush or reconfiguration must clear?

### G4. Mid-stream ADTS header change: which fields reconfigure, re-detection, and the old configuration's tail

**Spec and errata.** ADTS is informative (Annex 1.A, spec.txt 8200-8215). 1.A.4.3 (spec.txt 8451-8500) defines only ID, profile_ObjectType, sampling_frequency_index and channel_configuration, and defers the rest to ISO/IEC 13818-7. The spec has no text on fields changing between frames. Errata D4 (p4-5) says reconfiguration "can reopen detection". C16 (p16) says the ADTS output decision is made "at startup". D17 (p16) defines the trigger (core rate or channelConfiguration change) for LATM only.

**What is open.** Three things:
- which ADTS header changes count as a reconfiguration;
- whether implicit SBR/PS detection reruns afterwards;
- what happens to the old configuration's pending MDCT overlap and its d-sample SBR/QMF delay.

**Why it matters.** High severity. It affects HLS variant switches, spliced radio streams and playlists. It decides whether SBR is lost after a switch and whether the boundary has gaps, duplicates or clicks. ffmpeg observed:
- LC 24k mono followed by HE mono: re-detects SBR and goes to 2048 × 2 ch.
- HE mono followed by LC mono: one 1024 × 2 ch transition frame, then 1024 × 1 ch.
- HE 44.1k followed by HE 48k: segment A is bit-exact and no frames are added or dropped. B's first ~2000 output samples carry A content at full level, decaying by sample ~4096. State is not zeroed.

**Questions.** Splice whole ADTS frames: segment A (cut while loud) followed by segment B (starting silent). Cases:
- (a) HE 22.05k core to HE 24k core, stereo;
- (b) HE mono to HE stereo, same sfIndex;
- (c) LC 44.1k to HE 22.05k core, and the reverse;
- (d) LC 24k to the same 24k stream with SBR FILs starting at the splice and no header change;
- (e) a profile_ObjectType change only (LC to Main or LTP value), or an ID bit change only;
- (f) a protection_absent or number_of_raw_data_blocks change only;
- (g) HE v2 to HE v1.

For each case, answer:
1. Which header fields are treated as a reconfiguration trigger: sampling_frequency_index, channel_configuration, profile_ObjectType, ID, protection or RDB count?
2. Does implicit SBR/PS detection rerun at B's first frame? Does B's first frame come out at 2Fc and 2048 samples, later, or never? For (d), does SBR ever turn on without a header change, as D4/D17 suggest?
3. What are the per-frame rate, channels and nb_samples for the last 3 frames of A and the first 4 of B? How does the total compare with the sum of the two standalone decodes?
4. What happens to A's pending core overlap (1024 core samples) and its d-sample SBR/QMF delay? Is it emitted in A's format, dropped, or mixed into B's first frames (at which rate)? Measure this as A-correlated energy in B's first ~3000 output samples.
5. Is B sample-identical to a standalone decode from a fresh decoder? If not, when does it converge? Does PS stay active or restart?
6. When the SBR payload disappears after a join with no header change, does the decoder take the D7 QMF path (rate kept) or revert to plain AAC output?

### G5. Reference for time-differential envelope and noise coding when no matching previous frame exists

**Spec and errata.** §4.6.18.3.4 (spec.txt 48871-49014, ~p709-711) defines gE(k,0)=E'(k,L'E-1), g(0)=r'(L'E-1) and Q(k,0)=Q'(k,L'Q-1)+delta "from the previous SBR frame". It gives no initial values for E', Q', L'E or r'. The only missing-reference rule is enhanceLayDec, and it applies to scalable layers only (48876-48883). "Assumed to be zero for the first SBR frame" (spec.txt 49894-49897, 50051) covers HF-generator and adjuster variables, not the scalefactor history. The reset definition (48248-48256, ~p700) lists table-changing header fields. It says nothing about E'/Q' history, and nothing maps E'/Q' across a different master table, NLow/NHigh/NQ or kx. In the errata, C7 (p9) assumes a preceding frame exists. D7 (p6) does not say which reference the first df=1 payload after restoration uses. D10 (p10) range-checks 0..127 / 0..30 on differential results. C3 (p6) lists rebuild triggers only.

**What is open.** Which reference applies to bs_df_env[ch][0]=1 or bs_df_noise[ch][0]=1 in four situations:
- the first decodable SBR payload after start or seek;
- after N frames without SBR, or after a D7/D10 fallback;
- after a reset that changes the tables;
- after a change of envelope amplitude resolution.

**Why it matters.** High severity. Under the different readings (zero reference, rejection, stale history, index or frequency remap), HF level differs by tens of dB, and every later time-delta frame inherits the difference. It occurs at tune-in, after seeks, after SBR dropouts and at splices. With a zero reference, a negative running index would also trip D10.

**Questions.** One SBR element (SCE, or each channel of a CPE, coupled and uncoupled). The frame codes its first envelope and/or noise floor with df=1.
1. **No previous data** (first payload after start or seek, or after a gap or fallback):
   - (a) The previous indices are taken as 0. Band energy is then 64·2^(ΣΔ/a), and negative indices fail D10.
   - (b) The frame is rejected and the QMF path is used until a df=0 envelope arrives.
   - (c) Pre-gap indices are reused.
   Are envelope and noise handled independently (for example envelope df=0 with noise df=1)?
2. **Reset frame N whose header changes bs_start_freq, bs_stop_freq, bs_xover_band, bs_freq_scale, bs_alter_scale or bs_noise_bands, with df=1 in the first envelope or noise floor:**
   - (a) Previous indices by band index k. If the new table is shorter, truncate. If longer, what do the extra bands use: 0, the last value, or something else?
   - (b) Remap by QMF frequency, as in C7.
   - (c) A zero reference.
   - (d) Reject (QMF path) until a df=0 frame.
   Is the answer the same when only kx changes and NLow/NHigh/NQ stay the same? Does a header that repeats identical values (no reset) keep normal prediction?
3. **amp_res change between frames.** This covers the FIXFIX single-envelope override in frame N (1.5 dB) followed by a 3.0 dB frame N+1 with df=1, and the reverse. Are the stored indices rescaled (halved or doubled) before the deltas are added, or added raw?
4. **Coupling switch.** Does a switch of bs_coupling between the reference frame and the current frame change any of the above?

Observable: per-SBR-band HF energy above kx in frames N and N+1, compared with the hypotheses computed from known E' and deltas. Part B item G31 measures whether real encoders reach case 2.

### G6. SBR state when HF resumes after frames with no SBR data or a rejected payload

**Spec and errata.** Every inter-frame quantity is defined against "the previous SBR frame":
- E'/Q' (48876, 49013);
- lTemp, kx', bsco' (49690, "At start-up ... set to zero");
- bwArray' and bs_invf_mode' (49894-49897, zero for the first frame);
- l'A/L'E (50272);
- S'IndexMapped (50135);
- GTemp/QTemp (50399-50436, refilled only when reset=1);
- indexNoise (50453, 0 on reset);
- indexSine (50486, 0 for the first frame).

All of these are at ~p721-732. A resuming header identical to the last one gives reset=0 (48248, ~p700). Errata D7 (p6): with no fresh quantized data, or a failed parse, HF is disabled, and "the next usable header can restore HF reconstruction. A headerless payload alone after that reset does not reinitialize the spectrum. Prior overlap and synthesis history can still contribute to the first fallback samples." D10 (p10) covers range failures. C12 (p12) initialises smoothing history "on reset". Annex A Table 14 row 1 (p17) checks only rate, channel count and sample count for the header, no SBR, same header sequence.

**What is open.** Which histories are cleared, frozen or advanced across the fallback. Whether the restoring header counts as reset=1 or as a first frame. Whether "reinitialize the spectrum" means only the frequency tables.

**Why it matters.** High severity. After packet loss, partial corruption or splicing, the first one or two resumed frames differ audibly and in PCM: when HF returns, noise phase, sinusoid onset, chirp ramp, smoothing transient and attack handling. Our plan assumes resumption is reset=1, and that is our own assumption.

**Questions.** Setup: mono SBR at 24 to 48 kHz with a non-zero HF stimulus. bs_smoothing_mode=0. At least one noise band has invf mode not Off, and one band has bs_add_harmonic=1. A header is present in frame n-1. Frame n has no SBR payload. Variants: the FIL is removed, the extension type is changed to fill, or an envelope delta is pushed out of 0..127. Frame n+1 comes in three versions:
- (a) a valid payload without a header;
- (b) the same with an identical header;
- (c) like (b), with df=1 in the first envelope and noise floor.

Frame n+2 is a normal headerless payload.

1. Does variant (a) produce HF in n+1? Or does HF return only with a header, as D7 suggests?
2. For (b) and (c), which state model does n+1 and n+2 match?
   - **A, full first-frame re-init:** all previous-frame variables are zero, GTemp/QTemp are filled from envelope 0, indexNoise = indexSine = 0, and the sinusoid restarts at lA.
   - **B, reset=1 only:** GTemp/QTemp are filled from envelope 0 and indexNoise = 0. bwArray', invf', S'IndexMapped, lAPrev and indexSine carry over from the last HF-processed frame.
   - **C, full continuation:** if so, do indexNoise and indexSine advance per slot through the fallback frames or freeze?
3. In (c), is the delta base frame n-1's last envelope or noise floor, zero, or rejection? This links to G5.
4. Do the first slots of n+1 (up to 2·tE(L'E)-32) contain HF that belongs to n-1's trailing envelope, i.e. does lTemp carry across the gap?
5. Is the answer the same when frame n failed a D10 range check rather than lacking a payload?
6. Is the answer the same when the resuming header changes only non-reset fields (amp_res, limiter, smoothing)?

Observable: per-slot QMF/STFT energy above kx, noise-sequence correlation offset, sinusoid onset slot, and HF tonality (chirp), compared with A, B and C.

### G7. Parametric stereo with downsampled (32-band) SBR synthesis

**Spec and errata.** §1.6.5.4 (spec.txt 4606-4630, ~p67) requires downsampled SBR when the extension rate equals the core rate, and this is reachable with a leading AOT 29 or with psPresentFlag=1. Annex 8.A.3 (spec.txt 80333-80395, p1165-1166) defines PS only on the 64-band matrix feeding two 64-band synthesis banks. In that text, kmax = kx+M+7/27 and NR_BANDS is 71/91 (~p1149-1150). §4.6.18.4.3 (spec.txt 49276-49300, ~p698) uses only bands 0..31 and does not mention PS. Table 1.12 Note 3 (spec.txt 3514) caps the core at 24 kHz with PS for levels 2-4, which still allows 24/24 or 22.05/22.05. In the errata, D2 (p4) and Annex A (p17) cover equal-rate AOT 5 without PS (two equal channels). C1 says to use "the same QMF input through the two synthesis paths". C4/D5 cover only the frequency grid. No entry covers active PS with 32-band synthesis.

**What is open.** How PS interacts with the 32-band output and what the delay is. Whether PS is applied at all is shown by ffmpeg but is not stated by the errata's decoder.

**Why it matters.** High severity. It decides the stereo image, channel count and timing for equal-rate v2 streams. ffmpeg observed: leading AOT 29, leading AOT 5, and the tail form with ext = core and psPresentFlag=1 all give 2 ch at Fc, 1024 samples, and real PS stereo. The L-R energy ratio was 0.908, against 0.907 for the dual-rate decode. psPresentFlag=0 gives mono. The measured lag (4033 samples at 44.1 kHz dual-rate vs 481 at 22.05 kHz) does not scale by 2, so ffmpeg's framing confounds the delay.

**Questions.** Setup: a mono SCE at Fc = 22.05 or 24 kHz with N=1024, SBR and non-neutral IID/ICC in every frame. Signalling: (a) leading AOT 29, (b) leading AOT 5, (c) AOT 2 with an AOT 5 tail at ext = core plus 0x548 psPresentFlag=1, all with ext = core.
1. Is the output 2 ch at Fc, 1024 samples per frame, with L ≠ R following the cues?
2. Is the result identical to running the normal 64-band PS (hybrid analysis, decorrelator with the partial reset above kmax, mixing) and then dropping QMF bands 32..63 before 32-band synthesis? Or does PS see only bands 0..31, with kmax clamped to 32? The two differ only through transient-power estimates for stereo bands whose hybrid ranges cross QMF 32, and through the kmax boundary when kx+M+7/27 > 32. Test with kx+M > 32 and with IID/ICC changes near QMF 32.
3. What is the end-to-end delay in Fc samples, compared with dual-rate decoding of the same payload? Is it exactly half in samples, i.e. the same in time?
4. With a 48 kHz core and 48 kHz extension rate (out of profile for levels 2-4): same answer, or is PS ignored or rejected?
5. With N=960: 960 samples per channel?

## Severity: Medium

### G8. Smoothing, attack and noise history on the first SBR frame

**Spec and errata.** §4.6.18.7.1 (spec.txt 50050-50052, ~p727): previous-frame variables are zero for the first SBR frame. §4.6.18.7.6 (50399-50401, 50434-50436, ~p731) fills the first hSL columns of GTemp/QTemp from envelope 0 only when reset=1, and indexNoise is 0 only on reset (50453). indexSine is explicitly 0 "for the first frame" (50486). Reset compares header fields with "the previous SBR frame" (48221-48256, ~p700), which does not exist on a first frame. Literally, l'A = L'E = 0 gives lAPrev = 0 (~p729), so envelope 0 would be an attack envelope:
- δ=0;
- no smoothing;
- Q_Filt=0, so no injected noise;
- noise excluded from the boost.

Errata C12 (p12) initialises smoothing history "on reset" without saying whether start-up counts. C11 (p12) gives the attack rules without the first-frame case.

**What is open.** Whether start-up, seek or flush counts as reset, and whether lAPrev=0 applies to envelope 0 of the first frame.

**Why it matters.** Medium severity. It affects the first 4 QMF slots (256 output samples) and the whole of envelope 0 at every stream start, seek and implicit activation. It is audible as an onset artefact and breaks PCM matching.

**Questions.**
1. **Smoothing history.** First frame with smoothing_mode=0, FIXFIX (lA=-1) and steady envelope energy. Is the HF at full target gain from slot RATE·tE(0)? That means history is filled from envelope 0. Or does it ramp through the h_Smooth weights (about 1/3, 0.6, 0.85, 0.97, 1.0 of steady level), which means zero history?
2. **Attack state.** Is envelope 0 of the first frame treated as a previous-attack envelope? Signs would be no injected noise even with a high noise floor and no sinusoids, δ=0 in G, and no smoothing. Or is it treated as a normal envelope?
3. **Scope.** Is the answer the same at cold start, after a seek or flush with no header change, and on a mid-stream reset? Does a first header that sends all six reset fields as 0 change the outcome? Under a zero-previous-header reading that would give reset=0.
4. Does indexNoise start at 0 in all these cases?

### G9. Uncovered QMF slots when the leading border is later than the previous trailing overlap

**Spec and errata.** §4.6.18.5 (spec.txt 49671-49690, ~p721) builds X from Y' for l < lTemp and from current Y for lTemp ≤ l < lf, with lTemp = 0 at start-up. Y, W1/W2 and X_High exist only for RATE·tE(0) ≤ l < RATE·tE(LE) (~49948, ~50404-50446, ~p724-731). absBordLead = bs_var_bord_0 for VARFIX/VARVAR (~48754). Border continuity is required only by the informative encoder annex (spec.txt 59696-59700). In the errata, C9 (p11) covers only the previous envelope trailing into the current frame. C6 (p9) covers monotonicity within a frame. C12 (p12) covers "ordinary boundaries".

**What is open.** What Y is in slots [lTemp, RATE·tE(0)), and which history the 5-tap smoothing reads after such a gap. This arises legitimately on tune-in or seek: the first decoded frame is VARFIX or VARVAR with bs_var_bord_0 > 0, but lTemp = 0. It also arises at splices and with malformed continuity, for example FIXFIX followed by VARFIX with bord_0 = 2-3.

**Why it matters.** Medium severity. Up to RATE·3 = 6 QMF slots (384 output samples) of HF are undefined. Decoders may produce zero, stale or extended HF, or reject the frame, which gives clicks or dropouts of different sizes.

**Questions.**
1. **Case A:** decoding starts or resumes at a VARFIX/VARVAR frame with bs_var_bord_0 = b ∈ {1,2,3}. **Case B:** FIXFIX followed by VARFIX with bord_0 = 2 or 3. For slots lTemp ≤ l < RATE·tE(0) in bands kx..kx+M-1, the output is one of:
   - (a) zero, low band only;
   - (b) unadjusted transposer output;
   - (c) envelope 0's gains extended back to lTemp;
   - (d) the previous frame's last gains held;
   - (e) the frame's SBR rejected or the QMF path used, for this frame only or until the next header.
2. Is tE(0) used as transmitted for the energy estimate and the noise and sine index start, or treated as 0 in case A? Do the noise and sine indices advance over the gap slots?
3. At the first slot RATE·tE(0) after a gap, which 4 gain and noise values feed the smoothing filter: the previous frame's last 4 stored values regardless of the gap, or a reset-style fill from envelope 0?

Observable: per-64-sample HF energy in the first 2b slots compared with a continuous decode.

### G10. Associating an SBR fill element with its AAC element

**Spec and errata.** §4.5.2.8.2.2 (spec.txt 40783-40803, ~p593) says each SCE/CPE/independent CCE "must be succeeded by a corresponding SBR element", and gives the example <SCE><FIL SBR><CPE><FIL SBR>...<LFE><END>. Table 4.57 Note 1 (spec.txt 35421) says id_aac is "the id_syn_ele of the corresponding AAC element", without saying how it is found. Fill elements "can come in any order" (36636-36638), and any number is allowed (36749). Errata C2 and Table 5 (p5-6) give the byte budget and the treatment per element type. D7 (p6) covers an element with no fresh data.

**What is open.** Whether "succeeded by" allows intervening FIL/DSE elements, and what happens with duplicates, orphans, mismatched syntax, and changes in element order or tag. id_aac selects SCE or CPE syntax, so a wrong association desynchronises parsing.

**Why it matters.** Medium severity. Real muxes put DRC or ancillary FILs between an element and its SBR. Multichannel streams are affected the most.

**Questions.** Non-ER raw_data_block, SBR active and locked.
1. **Intervening elements.** <SCE><FIL DRC><FIL SBR>, <SCE><FIL EXT_FILL_DATA><FIL SBR>, <SCE><DSE><FIL SBR>, and the same with a CPE. Is the SBR applied, giving output identical to the adjacent case, or dropped (QMF path)?
2. **Duplicates.** <SCE><FIL SBR#1><FIL SBR#2>, where #2 differs (other envelopes, or a header with a changed bs_start_freq). Is the result as if only #1 were present, as if only #2 were present, or does state advance twice (for example df=1 chained through #1)? Which payload is the next frame's reference?
3. **Orphans.**
   - <LFE><FIL SBR(SCE syntax)> alone.
   - A FIL SBR before any SCE/CPE/CCE.
   - A FIL SBR after only a PCE or DSE.
   For each of these: is the payload skipped by its count, with no effect? Can it trigger implicit SBR activation and rate doubling (D4) under an undeclared ASC?
   - <SCE><LFE><FIL SBR>: does the SCE receive this payload ("most recent SCE/CPE/CCE") or not ("immediately preceding element")?
4. **Mismatch.**
   - <SCE><CPE><FIL SBR(CPE syntax)>, with the SCE's FIL missing in this frame only: does the CPE keep correct HF while the SCE takes the QMF path, and for how long (one frame, or until its next header)?
   - A FIL with SCE syntax after the CPE: does the CPE fall back, or produce corrupted HF?
5. **State identity.** When element order or element_instance_tag changes between frames (for example SCE,CPE followed by CPE,SCE, or an SCE tag 0 to 1), is the SBR/PS state keyed by type plus tag, or by position? Is HF continuous, or does it glitch and need a header?

### G11. How LFE is brought to the SBR output rate and delay

**Spec and errata.** §4.5.2.8.2.2 and §4.5.2.8.2.3 (spec.txt 40785-40787, 40816-40817, ~p593): LFE "must be delay adjusted and re-sampled to match the output sample rate". 4.6.18 (spec.txt 47954-51363) never mentions LFE. Pure upsampling (§4.6.18.5, spec.txt 49643-49700, ~p720-721) is defined for SBR channels without data: X_Low in all 32 bands, zero above, tHFGen=8, tHFAdj=2. Errata Table 5 (p5-6) says only "match the active output rate and delay without synthesizing an SBR high band". C10 (p10-11) defines pure upsampling only as the SBR fallback.

**What is open.** The resampler (the QMF pure-upsample path or another interpolator) and the exact delay, both dual-rate and downsampled.

**Why it matters.** Medium-low severity. It affects 5.1/7.1 PCM matching of the LFE channel and sub/main phase. ffmpeg observed: C delay 5057, LFE delay 5058. The C-LFE residual is lowest at a 1-2 sample offset (about 0.9% RMS). A low tone cannot discriminate between methods.

**Questions.** 5.1 HE-AAC, dual-rate.
1. C and LFE carry identical core spectra (the same ≤12 low MDCT lines, long window, sine shape), and C's SBR range lies entirely above them, or C has no SBR data. Is the LFE output sample-identical to C, or identical within float rounding? This is the same as asking whether LFE uses the 32-band analysis to 64-band synthesis path with the same tHFAdj/QMF delay (d beyond the core delay).
2. If not: what is the LFE's extra delay against an SBR channel, as integer plus fraction? With a 60 Hz or 1 kHz tone in LFE, which components appear between Fc/2 and Fo/2: images at Fc-f, QMF aliasing residue around -50 dB, or nothing?
3. Downsampled SBR: is LFE delayed through the 32-band QMF path (481 at Fc), or output with no added delay?
4. At the first frame and after a seek, does LFE get the same priming and fade-in as the SBR channels?

### G12. Implicit two-channel reservation and PS for a single SCE signalled other than by channelConfiguration 1

**Spec and errata.** §1.6.6.1.2 b (spec.txt 4704-4710, ~p69) ties the reservation to "channelConfiguration==1". §1.6.6.2 (4758-4761) says that with PS "the channelConfiguration will be one", which is descriptive. The profile text (spec.txt 3527-3528) allows PS in "exactly one AAC single channel element". 8.A (spec.txt 80305-80313, p1165) says to operate PS whenever ps_data is found. Errata C1 (p4-5), Table 3 (p4) and 11.1 (p13) speak of an "eligible SCE" without defining eligibility for a PCE layout. C1 also says "a configured two-channel core does not acquire PS". D18 (~p17) allows an in-band PCE trial update.

**What is open.** Three cases:
- channelConfiguration 0 with a PCE listing exactly one SCE, before any PS arrives;
- a header saying 2 channels while the payload holds a single SCE carrying PS;
- a mid-stream PCE switch between that layout and a multi-element layout.

**Why it matters.** Medium-low severity. It decides the channel count and PS activation for PCE-signalled mono HE-AAC and for HE-AACv2 written with a wrong header. ffmpeg observed: ADTS chCfg 2 over a single-SCE v2 payload puts the core in L and leaves R silent. That is a third behaviour (the source had no stereo image, so PS parsing is unconfirmed).

**Questions.** Implicit SBR, PS undeclared.
1. **chCfg 0 with a PCE holding exactly one front SCE** (in the ASC, or in-band as the first element of every raw block in ADTS chCfg 0).
   - Case A: no ps_data for N frames, then ps_data.
   - Case B: ps_data from frame 0.
   For each case: how many output channels from the first frame? Is L==R before PS? Does the count change when PS appears? Is the result identical to the chCfg 1 equivalent? Does placing the SCE as a side or back element, or adding an LFE, change the result?
2. **Header/payload mismatch.** ADTS channel_configuration=2, or an ASC with chCfg 2, but every block is one SCE with SBR and ps_data. Which of these happens:
   - (i) 2 ch with the PS image;
   - (ii) 2 ch with L==R;
   - (iii) SCE in channel 0 and channel 1 silent;
   - (iv) error or dropped frames?
   Is the answer different for ADTS and MP4?
3. **Mid-stream switch.** An in-band PCE switches from one SCE to SCE+LFE or to two SCEs, then back. Does the output channel count change at each switch, or stay at the first locked count (dropping or downmixing)? Does PS or the duplicated mono resume after switching back, and from which frame?

### G13. Which first ps_data frames end dual-mono output, and from what state stereo starts

**Spec and errata.** §8.6.5.1 (spec.txt 80215-80230, ~p1164) requires dual mono until a ps_data() arrives with enable_ps_header=1, all enabled cues df-coded, and num_env>0. The errata describe the examined decoder as laxer in places. D15 (p15) activates on "a valid PS header". D12 (p13) does not reject a dt-coded first envelope. C13 (p14) uses "defaults when no prior value" for num_env=0. D14 (p15) ramps a fresh instance from zero mixing coefficients until "valid endpoints have been generated".

**What is open.** Whether the examined decoder enforces the three 8.6.5.1 conditions, and what a skipped non-qualifying frame leaves behind.

**Why it matters.** Medium severity. It affects the stereo image in the first frames after a start, seek or broadcast join.

**Questions.** HE-AACv2 with non-silent mono content.
1. Frame 0 has a header and num_env>0, but an enabled IID or ICC is dt-coded. Is the output L==R? If stereo, which reference does dt use: zero indices or defaults?
2. Frame 0 has a header and num_env=0. Is the output L==R, or stereo from C13 defaults?
3. Frames 0..k carry headerless ps_data and the header first appears at k+1. Are frames 0..k L==R, with the headerless data ignored rather than buffered?
4. A non-qualifying frame (cases 1 or 2) is followed by a qualifying one. Does the first stereo region ramp from zero coefficients (D14), or from coefficients produced by the skipped frame? Is a header that arrived in the skipped frame kept for later headerless frames?
5. Is the rule the same after a reset or seek, i.e. for a fresh instance mid-stream?

### G14. Events that clear active PS state

**Spec and errata.** §8.6.5.1 (~p1164) covers start-up and random access. §8.A.3 (spec.txt 80394, p1166) prescribes a full decorrelator reset after a frame with no ps_data. D15 (p15) overrides that and keeps PS active across omissions. D15 also says to use dual mono "when the active PS state is cleared", without listing the clearing events. C15 (p15) covers the 20↔34 grid change. L1 (p5) says seek recovery needs "usable SBR and PS initialization data".

**What is open.** Which events clear PS state, and which parts of the state they clear.

**Why it matters.** Medium severity. After errors, seeks or SBR header changes, it decides between continued stereo, dual mono until the next PS header, and an audible ramp-from-zero dip.

**Questions.** PS active for several frames with non-neutral cues (for example IID +5 on all bands, ICC 3). From frame F on, frames carry only headerless dt-coded ps_data. Events at F:
1. an SBR header that rebuilds tables (start/stop/xover/freq_scale);
2. an identical SBR header;
3. an SBR header changing only limiter fields;
4. one frame with missing or unparseable SBR (D7);
5. one frame failing a D10 range check;
6. one rejected ps_data (see G17);
7. a flush or seek to F without re-initialising the decoder;
8. a LATM ASC at the same core rate (not installed, per D17), and one at a different rate (installed).

For each event, which of these happens from F on:
- (i) stereo continues, with no ramp;
- (ii) L==R until a qualifying PS header, then the D14 ramp;
- (iii) PS continues but the matrix ramps from zero, or the decorrelator restarts (an L-R transient);
- (iv) something else, described exactly.

Also:
- For event 4, does PS stereo continue during the fallback frames themselves?
- For any event that clears PS, which of these are reset: the saved PS header, the stored dt indices, IPD/OPD smoothing history, the H endpoint, and the decorrelator and hybrid delay lines?

### G15. A parseable ps_data inside an SBR frame rejected by a range check

**Spec and errata.** ps_data is nested in the SBR extended data (8.A.2, p1165; errata C2 p6). D10 (p10) disables HF for the element on envelope or noise range failures that are detected after the whole sbr_data has parsed. D15 (p15) covers only an absent PS payload. A D7 table-derivation failure makes ps_data unreachable, so that case falls under D15 and is not asked here.

**What is open.** Whether a cleanly parsed ps_data in a D10-rejected frame updates PS parameters, the header and the dt base, and whether PS runs on the QMF fallback signal.

**Why it matters.** Medium-low severity. It affects the stereo image and prediction continuity around corrupted or non-conforming frames.

**Questions.** v2 mono stream with PS active since frame 0. In frame n, SBR parses fully including valid ps_data, but an envelope index exceeds 127 or a noise index exceeds 30.
1. Is frame n stereo from n's new cues, stereo held from n-1, or L==R? Is it band-limited (no HF)?
2. Frame n+1 has dt-coded IID/ICC. Is the delta applied against n's transmitted indices or n-1's?
3. If n's ps_data carried a new header (for example a 20→34 mode change), does a headerless n+1 use the new mode or the old one?
4. Does frame n count as "ps_data present" for the decorrelator reset rule? During fallback, are kmax's kx and M taken as 32 and 0 (kmax 39/59)?

### G16. Is an omitted PS payload after activation processed exactly like a num_env=0 frame?

**Spec and errata.** The num_env=0 hold rules (spec.txt 77402-77404, 80183-80188; Tables 8.50-8.52, ~p1163) apply to a present ps_data. Errata D15 (p15): omission does not deactivate PS, and the retained configuration "can continue driving stereo processing". The Annex B D15 row (p18) says "Preserve established PS state". D16 (p15): a present num_env=0 frame builds a synthetic envelope and updates the phase history. C13 (p14) covers zero transmitted envelopes.

**What is open.** Whether an omitted frame advances the IPD/OPD smoothing history, whether its matrices come from the synthetic-envelope path or are copied from the last slot, and whether it affects the next frame's dt base or interpolation start.

**Why it matters.** Medium severity, and audible only with IPD/OPD enabled. It affects intermittent-PS encoders and stream edges.

**Questions.** PS active with enable_ipdopd=1, 20-band mode. Frame N-1's last envelope has IPD/OPD indices that differ from the earlier history, so the smoothing has not settled.
- Variant A: frame N carries ps_data with no header, frame_class 0 and num_env_idx 0.
- Variant B: frame N carries no PS extension, with otherwise identical SBR.

Frame N+1 has num_env>0 with all cues dt-coded.
1. Is frame N's PCM bit-identical between A and B?
2. Is frame N+1's PCM bit-identical? If not, does the difference vanish with IPD/OPD disabled? That would show that only the phase history differs.
3. In B, does N+1 decode its dt deltas against N-1's last envelope?
4. Does N+1's first region interpolate from frame N's final slot in both variants?

### G17. What "rejecting" PS data does: reserved modes, out-of-range indices, bad borders, overruns, duplicate payloads

**Spec and errata.** Tables 8.24 and 8.27 (spec.txt ~77303-77370, ~p1120-1121) mark iid_mode/icc_mode 6-7 reserved, so nr_iid_par and nr_icc_par are undefined. Index ranges exist only as table columns. border_position (spec.txt 77422) has no monotonicity rule. The extension loop (Table 4.65, spec.txt 35693-35713, ~p519; Table 8.A.1, spec.txt 80320-80336, p1165) runs while num_bits_left > 7 and subtracts ps_data()'s length. It does not cover an overrun, which leaves num_bits_left negative, and it allows a second EXTENSION_ID_PS. In the errata, D12 (p13) says "range checks still apply". 12.1 (p14) says decreasing endpoints "are rejected". C2 (p6) covers reserved extension ids only. D7 (p6) says failed "data parsing" disables HF, but does not say whether a PS parse failure counts. (All PS Huffman tables are complete prefix codes, so invalid codewords cannot occur. Only overruns are possible.)

**What is open.** What each rejection does, and what its scope and duration are.

**Why it matters.** Medium severity. Robustness on damaged or hostile streams: L/R output differs sharply between hold, dual mono, PS off, SBR off and mute.

**Questions.** Implicit v2 mono, 24 kHz core, 48 kHz output, 1024 framing, PS active. Inject one fault in frame N only:
- F1: header with iid_mode=6 or 7, or icc_mode=6 or 7, payload padded to the declared size.
- F2: df- or dt-reconstructed IID outside ±7 (coarse) or ±15 (fine), or ICC outside 0..7.
- F3: frame_class=1 with decreasing borders [20,10], or a last border > numQMFSlots-1 (for example 31 in a 30-slot frame).
- F4: bs_extension_size smaller than ps_data() consumes. Sub-case F4a: the overrun stays inside the FIL. Sub-case F4b: it runs past the FIL or AU end.
- F5: two back-to-back EXTENSION_ID_PS entries in one SBR payload, both with a header and the same modes, IID all +k in the first and all -k in the second (for example ±7 coarse).

For each fault, report:
- frames N-1..N+2 as channel count, rate, L==R, high band present, and image (N-1's parameters, defaults, the read-past values, or a ramp);
- which outcome applies: (a) clamp and continue; (b) discard and hold as for omission (D15); (c) dual mono for N only; (d) PS off until the next valid PS header; (e) the whole SBR element rejected under D7 (HF lost); (f) the frame muted or dropped;
- whether the outcome differs between a first-header frame and later frames;
- whether recovery comes at the next valid ps_data, the next PS header or the next SBR header;
- for F5, whether the first set, the last set or neither is heard, and whether N+1's interpolation starts from the second set's endpoint (state advanced twice);
- for F2, whether rejection covers the envelope, the PS frame or the SBR element.

### G18. bs_pointer values allowed by the field width but outside the grid

**Spec and errata.** Table 4.69 (spec.txt 35879-35915, ~p522) reads ptr_bits = ceil(log2(LE+1)) with no range note. The semantics (spec.txt 40632, ~p591) say only "Pointer to a specific border". Table 4.174 (§4.6.18.3.3, spec.txt 48835-48848, ~p709) gives middleBorder = LE+1-bs_pointer (FIXVAR/VARVAR) or bs_pointer-1 (VARFIX) for pointer > 1, and tQ = {tE(0), tE(middleBorder), tE(LE)}. Errata C6 (p9) rejects non-increasing borders without saying whether tQ is covered. D10 does not cover the pointer.

**What is open.** What happens with a degenerate tQ (middleBorder = 0 or LE, a zero-length noise floor) and with middleBorder outside [0, LE].

**Why it matters.** Medium-low severity. Only corrupt or fuzzed streams are affected, but the decoder must do something observable.

**Questions.** Patch bs_pointer without changing the bit count:
- (i) FIXVAR or VARVAR with LE=2 and pointer=3 (middleBorder 0);
- (ii) VARFIX with LE=2 and pointer=3 (middleBorder = LE);
- (iii) VARVAR with LE=4 or 5 and pointer 6 or 7 (middleBorder < 0), and VARFIX with LE=4 and pointer=7 (middleBorder > LE).

Does the decoder:
- (A) reject the frame's SBR (QMF path, for that frame or until the next header);
- (B) reuse the previous grid and data;
- (C) clamp, and if so to what value;
- (D) accept a zero-length noise floor, with the other floor spanning the frame?

Observable: HF energy and its time envelope, compared with pointer 0, pointer 1 and SBR-removed variants.

### G19. Chirp history and sinusoid continuity across table-changing resets

**Spec and errata.** §4.6.18.6.2 (spec.txt 49882-49897, ~p724) indexes bwArray'(i) and bs_invf_mode'(i) by noise band i, zero only for the first SBR frame. Table 4.175 takes newBw from the (previous, current) invf pair. A reset (48248-48256, ~p700) can change NQ and the fTableNoise borders. The spec gives reset rules for GTemp/QTemp and indexNoise but none for the chirp history. For sinusoids (§4.6.18.7.2, spec.txt 50079-50137, ~p727-728), the formula compares S'IndexMapped at the kx-relative index m. The prose ("for the same frequency range ... QMF subbands not covered by the previous SIndexMapped are assumed to be zero") points to absolute-subband matching, and covers only a growing range. In the errata, 9.3 (p11) gives only the arithmetic (Off→Low from 0 = 0.54375). C3 (p6) lists triggers. C11 (p12) gives midpoint placement. C12 (p12) covers smoothing and phases only.

**What is open.** Three points:
- the previous chirp and invf state per new noise band after NQ or border changes;
- whether a reset with unchanged noise bands clears it;
- absolute vs relative sinusoid matching when kx or fTableHigh changes, and whether a reset discards the previous sinusoid map.

**Why it matters.** Low-medium severity. For one frame after a reset, HF tonality and level change, and a sinusoid onset can move by up to a few envelopes.

**Questions.**
1. After a reset that changes NQ and/or the noise borders, what does each new noise band i use as bwArray' and bs_invf_mode'?
   - (a) the old value at index i, with bands ≥ old NQ taken as zero or Off;
   - (b) zero/Off for all bands, as on the first frame;
   - (c) the old value of the band covering the same QMF frequency.
   Worked example: steady Low in all bands, then the switch frame keeps Low everywhere. Under (b), newBw = 0.6 smoothed from 0 gives 0.54375. Under (a) or (c), 0.75 smoothed from ~0.75. Variant: steady Strong, then a reset frame sending Low or Off.
2. Does a reset that leaves NQ and the noise borders unchanged (for example a crossover-only change) also clear the history? Does a D7 fallback re-initialisation behave like a first frame (see G6)?
3. **Sinusoids.** Frames N-1 and N both flag bs_add_harmonic for a band. Frame N changes the header (kx and/or fTableHigh) and has lA ≥ 1 (FIXVAR with pointer 1, or VARFIX with pointer 2). Does the sinusoid appear before envelope lA in these cases?
   - (a) same absolute midpoint subband, new relative index;
   - (b) same relative index, new absolute subband;
   - (c) both unchanged (only bs_stop_freq or noise_bands changed);
   - (d) the band was not flagged in N-1.
   Does a reset discard the previous map, so that all cases behave like (d)? Does an unchanged header resend (no reset) keep continuity?

## Severity: Low

### G20. A header that changes PS band count or mixing type in a frame with num_env=0

**Spec and errata.** Under the spec, the grid follows iid_mode/icc_mode even with num_env=0 (8.6.4.6.1, spec.txt 79586-79594, ~p1160). On a 20↔34 change, Table 8.47 remaps h and resets the decorrelator and IPD/OPD state (79702-79738, ~p1156). With num_env=0, the matrices are held (Tables 8.50-8.52, ~p1163). The errata's examined decoder instead synthesises an envelope from "the preceding frame's final enabled indices" and evaluates a new endpoint (C13 p14, D16 p15). C15 (p15) remaps the endpoint and clears histories on a grid change. D12 (p13) predicts from "stored index at the same position".

**What is open.** How the examined decoder's index-level synthesis reads stale indices when the same frame changes the mode.

**Questions.** Frame N-1 has a header, IID/ICC on, IPD off, and envelopes. Frame N has a header, the same enables, frame_class 0, num_env_idx 0, and one of:
- (a) iid_mode/icc_mode 1→2 (20→34 bands, Ra);
- (b) 2→1;
- (c) 1→4 (same 20 bands, coarse→fine IID, Ra→Rb).

Then answer:
1. Is frame N identical to holding N-1's final matrix (plus the Table 8.47 remap in a and b)?
2. Or is a new endpoint computed from N-1's indices under N's mode? If so, are the indices remapped with Table 8.45/8.46 or read by raw position? Are they dequantized with the new quantizer and mixing type? Discriminator: give N-1 a coarse IID of 5 (16 dB) in one band. Case (c) then shows 16 dB under a hold and 8 dB under fine re-dequantization.
3. In (a) and (b), are decorrelator and IPD/OPD state cleared at N, or only at the next frame with envelopes?
4. Frame N+1 has the new mode and dt[0]=1. What does it predict from: remapped indices, raw old-grid indices, or nothing (rejection)?

### G21. IPD/OPD smoothing history when the phase-parameter count changes without a 20↔34 change

**Spec and errata.** §8.6.4.6.3.2 (spec.txt 79897-79917, ~p1159) maps history positions ne-1 and ne to the current count "using Table 8.45 and Table 8.46". Phase counts are 5, 11 and 17 for iid_mode 0/3, 1/4 and 2/5 (Table 8.24). Resets happen only on 20↔34 (79703-79737; errata C15 p15). Table 8.45 maps only upward. Table 8.46 maps only 34→20, with no 20→10 table. The text does not say whether history is kept on the coded grid or the stereo-band grid, nor whether smoothing happens before or after upward mapping. Errata D12 and D16 do not address this.

**Questions.** IPD/OPD on, with distinct non-zero phase indices before and after the switch. IID=0, ICC=0. Core energy only in the target stereo band (20-grid band 10, or 34-grid bands 11-16 and 5-10).
- (A) 20-band configuration: iid_mode 1→0 (11→5) and 0→1.
- (B) 34-band configuration with icc_mode 2 or 5: iid_mode 2→1 (17→11), 1→2, and 2→0 (17→5).

Report the per-envelope inter-channel phase for the first 2-3 envelopes after the switch, and which hypothesis it matches:
- H1: history per stereo band, zero above the coded range;
- H2: history on the coded grid, converted (duplicate up, average down, drop or zero where there is no counterpart);
- H3: unmatched positions zeroed on any count change.

Also confirm: does a disabled-phase frame with num_env=0 add a zero position to the phase history?

### G22. dt prediction base after a parameter-count increase in a non-conforming stream

**Spec and errata.** The spec forbids dt[0]=1 after a mode change (spec.txt ~77425-77500, ~p1123). Errata D12 (p13) says the examined decoder does not enforce this and predicts from "the previous envelope's stored index at the same position". The errata never say what is stored at positions the previous frame did not send, or whether storage holds raw or grid-mapped indices.

**Questions.** Frame k-2: iid_mode 1 (20 params), indices 0 in bands 0-9 and +6 in bands 10-19. Frame k-1: iid_mode 0 (10 params), all +3 (or the ramp 0,1,2,...). Frame k: iid_mode 1 with dt[0]=1 and all deltas 0. Which index applies per band in frame k?
- (a) k-1's raw indices at 0-9, and k-2's stale values at 10-19;
- (b) k-1's raw indices at 0-9, and 0 at 10-19;
- (c) k-1's values duplicated per Table 8.45;
- (d) rejection or fallback.

Repeat for ICC 20→34, for 10→34, and for 34→20 (a Table 8.46 down-mapped base, or raw positions 0-19). Does the answer change without a header in frame k?

### G23. Phase data present while enable_iid=0

**Spec and errata.** nr_ipdopd_par is assigned only inside if(enable_iid) (Table 8.9, spec.txt ~76574-76580, p1110). ps_extension loops over it whenever enable_ipdopd=1 (Table 8.10, ~76642-76730). The semantics forbid enable_ipdopd=1 with enable_iid=0 (~77473-77477, ~p1123). Errata D12 (p13) says the parser lacks a rejection based on the IID flag. 11.1 (p13) says the phase band count follows the IID mode.

**Questions.** An earlier header has enable_iid=1 with iid_mode 2 (17 phase params). A later header has enable_iid=0, enable_icc=1 with icc_mode 1, enable_ext=1, and enable_ipdopd=1 with non-zero IPD/OPD.
1. How many IPD and OPD values per envelope are read: 17 (stale), 11, 5, or none? Observable: which payload size keeps the following data parsing correctly.
2. Do the phases rotate the L/R inter-channel phase, compared with enable_ipdopd=0?
3. If they are applied, on which grid?
4. Same questions when no header ever had enable_iid=1: is the count 0, 5 or 11, or is the frame rejected?

### G24. extensionSamplingFrequencyIndex 15 (24-bit literal) and reserved indices 13/14

**Spec and errata.** The ASC syntax (spec.txt 3692-3706, 3843-3846) allows an index of 15 followed by a 24-bit literal. Table 1.18 (4100-4128) marks 13/14 as reserved. Errata D3 (p4) rejects the escape only for the core rate. D5 (p5): grid Fg = 2Fc, an unset extension rate defaults to 2Fc, and synthesis is downsampled when the extension rate is below 2Fc. D2 (p4) is the equal-rate rule.

**What is open.** Whether an escape or reserved index in the extension field: (a) fails configuration, (b) is accepted with the literal used in the D5 comparison, (c) is mapped to a nominal rate first, or (d) is treated as unset (2Fc).

**Questions.** AAC-LC with a 24 kHz mono core, with SBR payloads in every frame (and a second run without SBR).
- Tail form with literal 48000, 24000, 47999, 0, 96000 and 16777215.
- The same values with leading AOT 5.
- Index 13 and index 14 in both forms.
- Controls: index 3 and index 6.

Report: whether open or the first frame fails; the output rate and channel count; 2048 vs 1024 samples per frame; and HF energy above 12 kHz. For the tail form, does a bad extension field fail the whole ASC or fall back to implicit detection? Does literal 24000 follow D2 exactly as index 6 does?

### G25. Bounded-tail edge cases after the first 0x2B7 match

**Spec and errata.** The ASC tail (spec.txt 3828-3872) is read at a fixed position, guarded only by bits_to_decode() ≥ 16 before the marker and ≥ 12 before 0x548. Errata D1 (p4) replaces this with a bit-by-bit search up to "the first SBR sync pattern or fewer than 16 bits remain". Its vector covers only the clean case.

**Questions.** LC ASC at 24 kHz, chCfg 1, standard GASpecificConfig. The AUs carry real SBR (and PS where noted). Report the rate, channels, samples per frame and preroll, and whether the configuration is rejected.
- a1. 0x2B7 + AOT 29, rest zero.
- a2. 0x2B7 + AOT 22 + flag 1 + 48k index + extChannelConfiguration 1.
- a3. 0x2B7 + AOT 3, or 31-escape garbage.
- b. 0x2B7 + AOT 3 + filler, then a later 0x2B7 + AOT 5 + flag 1 + 48k index. Is the first match final (implicit detection runs, and from which frame?), or does the later marker enable explicit SBR?
- c1. AOT 5 + flag 1 with only 2 bits left.
- c2. Index 15 with a truncated literal.
- c3. No bits left for sbrPresentFlag. Ignored (implicit), SBR with a default rate, or config error?
- d1. A valid SBR tail, then 1, 3 or 8 zero bits, then 0x548 + psPresentFlag 0, on a v2 stream. Is the 0x548 marker searched for bit by bit (PS explicitly off, mono), or read only at the fixed position (undeclared, 2 channels)?
- d2. Same as d1 with flag 1 on a stream without PS.
- d3. 0x548 at the fixed position with fewer than 12 bits remaining.
- e. A 0x2B7 pattern occurring inside GASpecificConfig or PCE bits. Does the search window include those bits?

### G26. MP4 track switching sample descriptions mid-track

**Spec and errata.** §1.6.1 (spec.txt ~3657-3661) anticipates configuration updates via Systems but gives no decoder behaviour. Multiple stsd entries selected through stsc belong to 14496-12. Errata D17 (p16) gives the replacement rule for LATM only. D4 (p4-5) says only "separate event".

**Questions.** An MP4 track with two stsd entries.
1. Entry 1 is LC 44.1 kHz stereo for chunks 1..k. Entry 2 is explicit HE-AAC with a 22.05 kHz core and 44.1 kHz extension. Is entry 2's ASC installed at the first AU of chunk k+1, as D17 does for LATM?
2. SBR/PS-only differences:
   - (b1) entry 2 is implicit HE at entry 1's core;
   - (b2) entry 1 is implicit HE and entry 2 is explicit SBR-off at the same core;
   - (b3) entry 2 only adds PS.
   Is the D17 "no replacement" rule applied?
3. At the switch:
   - Output rate and channels.
   - Any dropped or inserted samples.
   - Whether entry 2's first frame is offset by d.
   - Whether entry 1's MDCT overlap is carried, faded or zeroed.
   - Whether D4 detection reopens.
4. Is the answer different for HE→LC, and for a switch to 48 kHz?

### G27. ADTS crc_check mismatch

**Spec and errata.** Tables 1.A.8-1.A.10 (spec.txt 8370-8412) give the syntax only. ADTS is informative (1.A.4.1) and defers to 13818-7. Errata D6 (p6) covers only the SBR CRC.

**Questions.** protection_absent=0 with one RDB per frame, and with number_of_raw_data_blocks_in_frame > 0. Frame k has a correct payload but one flipped CRC bit. Test LC, HE and HEv2.
1. Is frame k bit-identical to the correct-CRC decode (CRC ignored)? Concealed with the same sample count? Or dropped, shrinking the output by one frame?
2. If it is dropped or concealed, do frames k+1 onward match the clean decode, or do SBR/PS/QMF histories differ for some frames? (This follows G2.)
3. Is a header-CRC failure treated the same as a per-block CRC failure in multi-block frames?
4. Does a stream with protection_absent=0 and correct CRCs decode bit-identically to the same payload with protection_absent=1?

---

# Part B: Settled by black-box measurement on our side

These items are facts about artefacts (files written by encoders, the bitstream itself), or interop baselines. We will record them ourselves. The fdkaac runs use the locally built upstream libfdk-aac (`scratchpad/fdkbuild`, via AIBELL_FDK_LIB), because the system fdkaac refuses `-p 5`/`-p 29`.

### G28. Container conventions written by fdkaac (feeds G1)

**Already measured.** Input: 44.1 kHz, 1 s.
- `-p 5 -s 0`:
  - mdhd timescale 22050 (Fc), stts delta 1024.
  - iTunSMPB `00000800 000005DE 0000000000005622`: P=2048, Q=1502, L=22050, all core units.
  - `-G1`/`-G2` elst: media_time 2048, segment_duration 22050, also core units.
  - sgpd roll_distance -1 (AU units).
- `-p 5 -s 1`: timescale 44100. P=2048, Q=956, L=44100.
- P excludes d in both modes. The input-aligned trim is 2P+962 (dual) or P+481 (downsampled).
- HE-AACv2 shows priming 0xC00.

**Planned.** Complete the table for `-p 29` and for `-p 5`/`-p 29` × `-s 0/1` × `-G 0/1/2`:
- dump mdhd, stts, elst, sgpd/roll and iTunSMPB;
- encode a Hann burst or impulse at a known input sample;
- confirm, per row, that the input-aligned trim is k·P + d and the length is k·L.

Pass criterion: impulse at the input index ±0 samples and total length equal to the input length.

### G29. ffmpeg's container trim behaviour (interop baseline for G1)

**Already measured.**
- iTunSMPB only (dual): ffmpeg trims 2048 output samples, does not trim the end, and leaves a +3008 residue.
- elst (dual): 4096 trimmed, +960 residue, total 45056 samples.
- Downsampled: +481 residue in all `-G` modes.
- ffprobe start_pts on `he.m4a` is 1024 core ticks.

**Planned.** Patch elst media_time, mdhd timescale (Fc vs Fo) and stts delta (1024 vs 2048), and remux to fragmented MP4 (`-movflags frag_keyframe`). Decode with ffmpeg (with and without `-ignore_editlist`) and record:
- trimmed start and end;
- impulse position;
- ffprobe duration vs decoded sample count;

for G1 cases (1)-(4) and (6). This is recorded as ffmpeg's behaviour only. Precedence and the reference player's behaviour stay in G1.

### G30. Scope and persistence of the FIXFIX single-envelope amp_res override

**Spec and errata.** Table 4.69 (spec.txt ~35865-35870, ~p522) writes `if (bs_num_env[ch]==1) bs_amp_res = 0` inside sbr_grid(ch), on an unindexed variable. In the uncoupled CPE (Table 4.66, spec.txt 35738-35746, ~p520), both grids are read before either sbr_envelope(). Table 4.72 (35960-36015, ~p523) makes amp_res select the start-value width (7/6 bits, balance 6/5) and the Huffman tables. Errata C8 (p10) says the override applies to "a one-envelope FIXFIX grid", without channel scope or persistence. C3 (p6) says absent headers retain settings.

**Why it matters.** High severity if it is wrong, because the wrong reading desynchronises the rest of the payload (including PS).

**Questions settled by bit accounting:**
1. Does the override apply only to the channel whose grid is FIXFIX-1, or to the whole element, in both directions (ch0 FIXFIX-1 with ch1 multi-envelope, and the mirror)?
2. Does it persist into later headerless frames?
3. Does SBR_STEREO_BASE or a CCE change the answer?

**Planned.** Scan fdkaac stereo HE-AAC output at several bitrates with our parser. Find uncoupled CPE frames with asymmetric grids (one channel FIXFIX-1, the other multi-envelope or VAR), and FIXFIX-1 frames followed by headerless multi-envelope frames. For each, parse under every reading. Only the correct reading consumes exactly the extension bit budget with consistent fill bits.

**Fallback.** If no such frame occurs, craft stereo zero-core streams for both readings, decode with ffmpeg, and compare per-channel HF level. In that case the question moves to Part A as a high-severity item, because ffmpeg is then only one decoder's opinion. The time-delta rescaling question across an amp_res change stays in G5.

### G31. Reachability of df=1 after a table-changing header in real streams (severity for G5)

**Planned.** Encode fdkaac HE-AAC ADTS at the same sample rate and different bitrates (different start/stop/crossover/noise tables). Splice them at frame boundaries, and also scan bitrate-switched streams. With our parser, check whether the first frame after a header change ever has bs_df_env[ch][0]=1 or bs_df_noise[ch][0]=1. Also check how often fdkaac emits a first decodable frame (after an arbitrary cut) with df=1, and with a VARFIX/VARVAR leading border > 0 (reachability of G9).

This sets the practical severity of G5 and G9. It does not answer them.
