# Strict-vs-pragmatic audit (2026-05-14)

## Why

Packet.NET's philosophy: **spec-compliant by default; pragmatic
accommodations for real-world peers are named opt-in flags in code,
not silent defaults**.

This document inventories every place where the current code accepts
something the strict spec wouldn't require. Each row will be lifted
into a named flag on a `…ParseOptions` record. Defaults stay where
they are today (lenient) - the change is that each accommodation
becomes discoverable, individually toggleable, and documented.

Outcome of this audit feeds the design of `Ax25ParseOptions` /
`AprsParseOptions` and the per-implementation presets (`Strict`,
`Bpq`, `Xrouter`, `Direwolf`, `AprsIs`).

## Packet.Core

Single pragmatic choice. The CRC and the bulk of `Ax25Address` are
spec-pure.

| Location | What we accept | Strict spec says | Driver | Flag name | Default |
|---|---|---|---|---|---|
| `Callsign.cs:30` constructor | `Base.Length` 0-6 | §3.12 "the call sign is made up of upper-case alpha and numeric ASCII characters only" - singular *characters*, plural, implying ≥1. §6.1.1 "operation with destination addresses other than actual amateur call signs is a subject for further study" acknowledges it happens but doesn't bless it. | BPQ's `>IS` ID beacons + PD4R-12 QRV broadcasts (all-space wire slots). PR #85 / 42 frames in a 36 h corpus. | `AllowEmptyCallsignBase` | `true` |

`Callsign.Parse` / `Callsign.TryParse` stay strict by design - they
parse user-typed input where empty is a typo. The flag only affects
the wire-parse path through `Ax25Address.Read`.

## Packet.Ax25

The frame parser is mostly strict. One genuine pragmatic
accommodation, plus a couple of borderline interpretation choices and
some gaps in spec-enforcement that aren't *pragmatic* per se but
should be tracked.

### Pragmatic accommodations

| Location | What we accept | Strict spec says | Driver | Flag name | Default |
|---|---|---|---|---|---|
| `Ax25Frame.cs:344–348` `TryParse` else-branch | Capture trailing bytes as `Info` on **any** non-I/UI frame, including S frames | §3.5 "The Information Field follows the Control Field in I-frames, and the Control or PID field in UI, FRMR, XID and TEST frames." S frames are not in that list - they have no info field. | Defensive: corrupted S frames sometimes carry trailing bytes; FRMR/XID/TEST legitimately have info. Capturing-all sidesteps "which U-frame is allowed an info field" classification. **Note (2026-06-02):** accepting the info at parse no longer means silently processing the frame as valid - `Ax25FrameClassifier` now classifies an info-bearing S frame or no-info U frame (SABM/SABME/DISC/UA/DM) as `InfoNotPermittedInFrame` (DL-ERROR M), so the figc4.x "information not permitted" error-input transition fires at the data-link layer. Strict still rejects the frame outright at decode. | `AllowInfoOnSupervisoryFrames` | `true` |
| `Ax25Frame.cs` `TryParse` (pre-construct guard) | A command-only U-frame (SABM/SABME/DISC) whose address C-bits don't mark it a command (`!IsCommand`) | §4.3.3.1 / §6.1.2 - SABM, SABME and DISC are *always* commands | Legacy AX.25 v1.x peers predate the v2.0 command/response C-bit encoding, so their connect/disconnect frames don't set the v2.2 command bits; rejecting by default would break v1.x interop. Strict drops such a frame at decode so a bogus-direction SABM can never open a session. (#142, 2026-06-10) | `AllowCommandFrameAsResponse` | `true` |

### Spec interpretations (not pragmatic)

| Location | Choice | Why it's not a flag |
|---|---|---|
| `Ax25FrameClassifier.cs:79` returns `ControlFieldError` for unknown control bytes | The spec mandates a response (FRMR per §4.3.3.9), not a parse rejection. Emitting an event is the correct way to surface this to the session machine, which then sends FRMR. | Spec-compliant. |
| `Ax25Frame.IsUi` / `PollFinal` / `IsCommand` / `IsResponse` mask the right bits per §4.2 / §6.1.2 | Per spec; the masking is the decoding rule, not pragmatism. | - |

### Missing strictness (not pragmatism; under-enforcement)

These aren't pragmatic *choices* - they're checks the parser could be
making but isn't. Worth tracking separately so we don't conflate
"deliberately accept" with "didn't bother to reject".

| Location | What's missing | Spec ref | Severity |
|---|---|---|---|
| `Ax25Frame.TryParse` | No reject of S-frames that carry a PID byte | §3.5 | Medium - misclassified S would be accepted with a phantom PID. (Connected to `AllowInfoOnSupervisoryFrames` above - same code branch.) |
| `Ax25Frame.TryParse` | No length check ≤256 info bytes on I/UI | §3.5 (default paclen 256) | Low - corpus shows all payloads ≤240B; spec allows negotiated paclen >256 via XID anyway. |
| `Ax25Frame.TryParse` | No mod-128 (SABME-initiated session) support | §4.2.2 | N/A - separate work item, not a flag. |
| `Ax25Frame.Factories.cs` | No reject of SABME construction when caller expects mod-8 context | §4.3.3.2 | Low - never observed in BPQ corpus; SABME is the construction-time concern, not parser. |

### XID information-field codec (`XidInfoField` - §4.3.3.7 / Fig 4.5)

The XID parameter-negotiation TLV codec (added with the v2.2 arc V3, part 1). The encoder (`XidInfoField.Encode`) is unconditionally strict - it never emits a malformed information field. The parser's two leniency knobs live on `XidParseOptions` (defaulted off; `XidParseOptions.Lenient` turns both on). These are *new* acceptance, so the default is strict per the CLAUDE.md rule.

| Location | What we accept | Strict spec says | Driver | Flag name | Default |
|---|---|---|---|---|---|
| `XidInfoField.TryParse` GL check | A Group Length that claims more parameter bytes than the buffer holds (clamp to available) | §4.3.3.7 ¶1021 - GL is the exact parameter-field length | Defensive: a peer that mis-sizes GL or appends garbage past the parameter field. No confirmed corpus yet (XID is BPQ-only on our interop matrix); seeded off until interop verifies a real driver. | `AllowGroupLengthOverrun` | `false` |
| `XidInfoField.TryParse` PI/PL check | A trailing PI with no PL octet, or a PL whose PV runs past the parameter field (take what remains) | §4.3.3.7 ¶1023 - the parameter field is an exact run of complete PI/PL/PV triples | As above - tolerate a truncated trailing parameter. Seeded off until interop verifies a real driver. | `AllowTruncatedParameter` | `false` |

Note: unrecognised PIs, `PL=0` (PV-absent ⇒ default), and the ISO-8885-only Tx variants (PI=5/7) are **not** leniency - §4.3.3.7 ¶1024 mandates skipping unknown PIs and treating an absent/zero-length parameter as "use the current/default value". The strict parser does all of this; it's spec-compliant behaviour, not a flag.

Nor is an I Field Length Rx under eight bits (#894): the value is a limit a transmitter "may not exceed" (§4.3.3.7, §6.3.2) and the spec sets no minimum, so it negotiates N1 to 0 and the link carries no information field, with sends refused and one warning logged at negotiation. A floor would exceed the peer's limit and ignoring the parameter would keep ours, so neither is offered, even as a flag.

### XID HDLC-Optional-Functions octet order - MSB-first (conformance bug fix, not a flag)

The 3-octet HDLC Optional Functions parameter value (PI=3, PL=3) is transmitted/parsed **most-significant octet first** (big-endian) - `HdlcOptionalFunctions.ToOctets()` / `FromOctets()` default `lsbOctetFirst: false`. This is a **bug fix**, not a leniency toggle: AX.25 v2.2 **§3.8** ("Order of Octet and Bit Transmission") sends multiple-octet fields "high-order octet first", but the historical codec emitted the value **least-significant octet first**, which is wrong against §3.8 *and* every real implementation, and it broke SREJ negotiation with LinBPQ outright. (Figure 4.6 *prints* the PV LSB-octet first - `82 A8 22` - so the old codec matched the figure's printed bytes but violated §3.8; the figure rendering is itself in error, like the same figure's documented ABM off-by-one below.)

| What | Old (buggy) | Correct (now default) | Evidence |
|---|---|---|---|
| HDLC Optional Functions PV octet order | LSB-octet first (`field & 0xFF` first) - e.g. mod-8+SREJ+SREJ-multi serialised `84 A4 22` | **MSB-octet first** (`field >> 16` first) - the same selection serialises `22 A4 84` | **AX.25 v2.2 §3.8** (normative): multiple-octet fields are sent "high-order octet first". In our bit-numbering the always-1 Extended-Address bit is bit 7 (the low-order octet); §3.8 puts that low octet *last* on the wire, so the §3.8-correct PV for the figure's selection is `22 A8 82`. Figure 4.6 instead prints `82 A8 22` - the ext-addr/low octet *first* - i.e. LSB-octet first, contradicting §3.8 (a figure-rendering error). **Dire Wolf** `xid.c` and **LinBPQ** `L2Code.c` both serialise high-order octet first on the wire (direwolf writes `(x>>16),(x>>8),x` and parses `pval=(pval<<8)+*p`; LinBPQ writes `xidval>>16` first and parses `value=(value<<8)+*p++`), i.e. §3.8-conformant MSB-octet-first. **Proven on the wire** (`SrejXidViaNetsim`, `Category=Interop`): BPQ accepts the MSB-first PV and answers XID selecting SREJ-multi + mod-8; it silently drops the LSB-first PV (fails BPQ's `OPMustHave`/`OPSREJMult` check → no SREJ ever negotiated). |

`ToOctets`/`FromOctets` carry a `lsbOctetFirst` parameter (default `false`) so the legacy layout can be reproduced for regression study, but the production path (`XidInfoField.Encode`/`TryParse`, the management-data-link offer) always uses the spec-correct MSB-first order. **Cross-stack note for the lead: ax25-ts must apply the identical octet-order fix** - until it does, the two stacks emit byte-reversed HDLC Optional Functions and only one will negotiate SREJ with BPQ/direwolf. This is a behaviour change, not a named-flag-inventory change, so `parity-check.mjs` will *not* flag it; the TS leg needs an explicit matching change. **Upstream**: candidate `packethacking/ax25spec` issue - Figure 4.6 prints the HDLC Optional Functions PV least-significant-octet first (`82 A8 22`), contradicting the normative §3.8 "high-order octet first" (which §3.8 itself muddies with a "(little endian)" aside; implementations follow the "high-order octet first" phrase). A second Fig 4.6 rendering defect alongside the ABM off-by-one below; flagged for Tom.

### XID pre-SABM SREJ negotiation - the LinBPQ accommodation (`PreConnectXidNegotiatesSrej`)

Genuine de-facto pragmatism (a *connect-strategy* knob, not a figure defect and not a parser leniency), so it lives on `Ax25ListenerOptions` (mirrored in the live-reseed `Ax25SessionParameters`), default **on**.

| Knob | Spec / figure model | De-facto (default-on) behaviour | Evidence | Default | Off restores |
|---|---|---|---|---|---|
| `Ax25ListenerOptions.PreConnectXidNegotiatesSrej` | The AX.25 v2.2 figures negotiate XID **after** the connect: figc4.6 raises MDL-NEGOTIATE on the UA (what the v2.2/SABME path + direwolf do). | On a **mod-8** dial, run an XID command/response **before** the SABM, advertising SREJ + SREJ-multiframe at mod-8; the peer's XID response sets `SrejEnabled` (mutual result). If no XID response arrives, revert to go-back-N and proceed to a plain SABM - always safe. | **LinBPQ does mod-8 SREJ but only when XID *precedes* the SABM**: `L2Code.c ProcessXIDCommand` runs on the no-active-link path and sets `LINK->Ver2point2` (switching its reject scheme to SREJ); an XID on an established link is ignored (verified: BPQ never answers a post-connect XID on the netsim port). Proven on the wire (`SrejXidViaNetsim`): XID-before-SABM → BPQ SREJs a dropped I-frame; plain SABM (no XID) → BPQ REJs it (go-back-N). | `true` | the historical plain-SABM mod-8 dial (always go-back-N; no pre-connect XID). |

### SREJ sent as a command - the de-facto accommodation (`SrejCommandIgnored`)

A session **quirk** (`Ax25SessionQuirks`), default **on**, cleared by `StrictlyFaithful`. It suppresses the *retransmission* an SREJ **command** asks for while still honouring the N(R) acknowledgement it carries.

| Knob | Spec / figure model | De-facto (default-on) behaviour | Evidence | Default | Off restores |
|---|---|---|---|---|---|
| `Ax25SessionQuirks.SrejCommandIgnored` | The **corrected** figc4.5 (`ax25sdl` 0.10.1+ ← `packethacking/ax25spec#65`) gives all four SREJ-received paths a native single-frame selective retransmit - including the command paths `t24_srej_received_no_yes_*_no`, which now carry `PushOldIFrameNROnQueue │ LMDataRequest │ StopT3 │ StartT1 │ ClearAcknowledgePending`. Taken literally, a received SREJ command is actionable. | Process the acknowledgement, ignore the retransmission request. | **§4.3.2.4** - "The SREJ frame is only sent as a response" - so a peer sending one is already off-spec. **direwolf** omits the path outright (`src/ax25_link.c` `srej_frame`: *"Command path has been omitted because SREJ can only be response"*). **LinBPQ** gates the resend on `if (MSGFLAG & RESP)` (`L2Code.c` SFRAME) while still processing the ack. Nobody sends one; nobody acts on one. | `true` | the corrected figure exactly as drawn - the command form selectively retransmits N(r). |

**Why this needed a flag at all.** Before the correction, the command paths carried *only* the go-back-N `Invoke Retransmission`, which the then-current selective-retransmit workaround skipped - so the command form retransmitted nothing **by accident**, as a side effect of working around a buggy figure (packet-net/packet.net#234 documented that as deliberate-and-spec-aligned, and predicted this revisit). The correction made it actionable for the first time, which is a real behaviour change and therefore a named decision rather than something absorbed in a dependency bump (#674).

**Known cost.** A genuine SREJ *response* whose C/R bit is flipped by noise reads as a command and is ignored, so that recovery waits for T1 rather than getting a selective retransmit. Every surveyed stack makes the same trade.

**`Ax25Spec38SrejSelectiveRetransmit` has been retired** (2026-08-03). With the corrected tables it was inert - it rewrote `Push*OnQueue` verbs and skipped `InvokeRetransmission`, and neither survives on any SREJ path in 0.10.2 - so the quirk, its dispatcher interception and its three synthetic tests are gone. Nothing it protected was lost: the selective-retransmit behaviour now comes from the figure itself and is covered end-to-end by `DataLinkSrejUnderLossTests` driving the real tables, which is stronger coverage than feeding the dispatcher hand-authored verb lists that the tables no longer emit.

### A repeated UA after the connect - duplicate delivery (`Ax25Spec114RepeatedConnectUaIgnored`)

A session **quirk** (`Ax25SessionQuirks`), default **on**, cleared by `StrictlyFaithful`. It drops a second delivery of the UA that just connected a dial, rather than reading it as an unexpected UA and resetting the link (packet-net/packet.net#842). Not a figure defect: figc4.4 matches the prose; the deviation is on record for v2.3 as packethacking/ax25spec#114.

| Knob | Spec / figure model | De-facto (default-on) behaviour | Evidence | Default | Off restores |
|---|---|---|---|---|---|
| `Ax25SessionQuirks.Ax25Spec114RepeatedConnectUaIgnored` | figc4.4 connected-state UA (`t17_ua_received_*`): DL-ERROR, Establish Data Link, back to AwaitingConnection (or AwaitingV22Connection). §6.5 ¶2: "A TNC initiates a reset procedure whenever it receives an unexpected UA response frame." The figure keeps no memory of the UA that connected the link, and the spec does not consider duplicate delivery, so every UA in the connected state is "unexpected". | A UA in the connected state that is byte for byte the UA that took the dial to Connected, and is the next frame the peer sent, is dropped (any number of copies). Anything else runs the figure: a UA that differs, or one after other traffic from the peer, which may mean the peer really did reset (a retried SABM answered after it had sent data). | **LinBPQ** with two AXIP `MAP` lines for one address sends every frame once per line, so a dial sees UA, UA and the figure loops for ever (SABM, UA, UA, SABM...); seen in DAPPS's end-to-end tests against pdn. **LinBPQ** itself discards every UA on a link that is up (`L2Code.c` `SDUFRM`: *"DISCARD - PROBABLY REPEAT OF ACK OF SABM"*), and the **Linux kernel** drops them too (`ax25_std_in.c` `ax25_std_state3_machine` has no UA case); **direwolf** and **rax25** follow the figure. Since #874 `Ax25Spec114UnexpectedUaIgnored` covers every UA on an up link and this row is the narrow case with that off. | `true` | the figure as drawn - the repeated UA resets the link. |

**Why not drop duplicate datagrams at the AXUDP port instead.** A duplicate is not only an AXUDP artefact, and a transport-level filter would have to guess from timing which identical datagrams are copies. The session knows exactly which UA connected the link and what arrived since, so the rule needs no clock.

### A UA on a link that is up (`Ax25Spec114UnexpectedUaIgnored`)

A session **quirk** (`Ax25SessionQuirks`), default **on**, cleared by `StrictlyFaithful`. It drops every UA received while the link is Connected or in Timer Recovery, rather than reading it as the §6.5 unexpected UA and resetting the link (packet-net/packet.net#874). It subsumes `Ax25Spec114RepeatedConnectUaIgnored`, which stays for the narrow case on its own. Not a figure defect: figc4.4 and figc4.5 match the prose; the deviation is on record for v2.3 as packethacking/ax25spec#114, and the figc4.5 modulus omission the same work uncovered as packethacking/ax25spec#115.

| Knob | Spec / figure model | De-facto (default-on) behaviour | Evidence | Default | Off restores |
|---|---|---|---|---|---|
| `Ax25SessionQuirks.Ax25Spec114UnexpectedUaIgnored` | figc4.4 connected-state UA (`t17_ua_received_*`) and figc4.5 Timer Recovery UA (`t11_ua_received`): DL-ERROR, Establish Data Link, back to AwaitingConnection (or AwaitingV22Connection). §6.5 ¶2: "A TNC initiates a reset procedure whenever it receives an unexpected UA response frame." The figures keep no memory of what was sent, so every UA on an up link is "unexpected". | A UA received in Connected or Timer Recovery is dropped before dispatch, whatever its F bit and whatever the peer sent before it; nothing else changes. A station sends UA only to answer a SABM, SABME or DISC, and on an up link this end has none outstanding, so the UA can only be a late or repeated answer to the SABM(E) that set the link up. The one case where it meant more is kept: a figure-following peer resets on our retry and sends again from N(S) = 0, and a plain drop would take its restarted frames for duplicates and acknowledge them to nobody (found in review). So the dropped UA is remembered; if the peer's next I frame is a 0 with new bytes while V(r) is not 0, the UA is dispatched then and the figure's reset runs, told at both ends. A 0 with the bytes already taken is a duplicate or retransmission; an in-sequence frame past 0 forgets the UA. | **pdn to pdn** through DAPPS: two nodes dial each other at once, one dial's T1 runs out while its SABME is still queued behind a slow transmitter, the peer re-acknowledges the retry (#857), and that UA reaches the dialler after the peer's first data, outside #842's window; the figure reset on it, the peer reset on the resulting third SABME, both queues were discarded and the link went silent with data outstanding (about one round in 40 over a simulated channel). The crossed-dial explorer (`CrossedDialExplorationTests`) reaches the same reset in most orderings in which one T1 fires before the crossing completes, with no frame lost. **LinBPQ** discards every UA on a link that is up (`L2Code.c` `SDUFRM`: *"DISCARD - PROBABLY REPEAT OF ACK OF SABM"*) and the **Linux kernel** drops them too (`ax25_std_in.c` `ax25_std_state3_machine` has no UA case); **direwolf** and **rax25** follow the figure. | `true` | the figure as drawn: every UA on an up link resets it, unless `Ax25Spec114RepeatedConnectUaIgnored` absorbs it. |

### A repeated SABM(E) after the connect - a lost UA (`Ax25Spec50RepeatedConnectSabmReacknowledged`)

A session **quirk** (`Ax25SessionQuirks`), default **on**, cleared by `StrictlyFaithful`. It answers a retry of the peer's connecting SABM(E) with UA again, rather than reading it as the §6.5 reset and discarding what this end has queued (packet-net/packet.net#856). Not a figure defect: figc4.4 / figc4.5 match §6.3.3. The deviation is on record for v2.3 as packethacking/ax25spec#50 (the rule as implemented is in the comment there).

| Knob | Spec / figure model | De-facto (default-on) behaviour | Evidence | Default | Off restores |
|---|---|---|---|---|---|
| `Ax25SessionQuirks.Ax25Spec50RepeatedConnectSabmReacknowledged` | figc4.4 connected-state SABM(E) (`t14_sabm_received_*`, `t15_sabme_received_*`; figc4.5 the same in Timer Recovery): UA, DL-ERROR (F), and with V(s) != V(a) Discard I Frame Queue and DL-CONNECT indication, V(s) = V(a) = V(r) = 0. §6.3.3: "If the TNC receives a SABM(E) command while in the information-transfer state, it follows the resetting procedure outlined in Section 6.5." The figure keeps no memory of the SABM(E) that set the link up, and the spec does not consider the peer retrying it because our UA was lost (§6.3.1 has it retry on T1). | A SABM on a mod-8 link, or a SABME on a mod-128 link, received while Connected or in Timer Recovery from a peer whose SABM(E) this session answered with UA (figc4.1 in Disconnected, crossing our own dial in AwaitingConnection / AwaitingV22Connection, or resetting a connected link), while the peer has sent nothing since that moved a sequence variable (no I, RR, RNR, REJ or SREJ frame), is answered with UA (F = P) and nothing else happens. UA, XID, UI and TEST leave the window open, since none of them moves a sequence variable. (Since packet-net/packet.net#874: a first version closed it on any frame but a UA, which a second XID response during the probe did, and wanted a byte-for-byte copy.) The ends stay in step even if the peer meant a reset: it has sent and acknowledged nothing, so our outstanding frames are retransmitted from N(S) = 0. A SABM(E) of the other modulus, or one after an I or S frame, runs the figure; so does one on a link we dialled from a peer whose call we never answered, since on the wire it is the same frame as a peer that started over, which the node hands to a fresh owner. | **pdn to pdn** through DAPPS (RHPv2 `crossed:true`, #853): both dial at once, one UA of the crossing is lost, the connected end sends at once, the other retries its SABME, and the reset threw the data away (about 1 round in 9 on node-v0.57.0). The same happens to a banner sent on any call we answer when our UA is lost. **LinBPQ** answers every SABM on a link that has had no I frame yet with UA and no reset (`L2Code.c`: *"REPEAT OF ORIGINAL SABM COS OTHER END MISSED UA ... IF SABM REPEATED BEFORE THIS, I'LL ASSUME CONDITION 4, AND JUST RESEND THE UA"*). The quirk is narrower on purpose: only from a peer whose call we answered, and closed by any S frame from the peer too. | `true` | the figure as drawn - the repeat resets the link and discards the I-frame queue. |

**Why not make the crossing itself connect (the other end).** §6.3.6.2 says two stations whose SABM(E)s cross "both enter the indicated state", but figc4.2 / figc4.6 answer the crossing SABM(E) with UA and wait on for their own UA (`t16_sabm_received`, `t15_sabme_received`), and the figure is the source of truth here (plan §2.1). Connecting on the crossing would also make our own UA, when it does arrive, an unexpected UA in the connected state, which figc4.4 resets on. And the retry is not only a crossing artefact: any peer whose UA from us was lost sends it, so the fix belongs at the end that receives it.

### XID Classes-of-Procedures ABM bit (spec worked-example defect)

| Location | Choice | Why it's not a flag |
|---|---|---|
| `ClassesOfProcedures.ToOctets` puts Balanced-ABM at **bit 0** (half-duplex ⇒ `0x21 0x00`) | Figure 4.5's table and §6.3.2 ¶1077 ("Bit 0 is always a 1") put ABM at bit 0. Figure 4.6's worked example instead shows `0x22 0x00` - it placed the always-1 ABM bit at position 1. (The HDLC-Optional-Functions PV is serialised most-significant-octet-first per §3.8 - see the octet-order section above - the order direwolf / BPQ use on the wire; Fig 4.6 prints *that* field LSB-first, a separate figure error.) We follow the normative table/prose for the ABM bit, so it is bit 0 and half-duplex encodes `0x21`. | Spec-table-vs-figure contradiction, like the APRS `h`-timestamp row - we follow the table. The duplex selection (bit 5) - the only field a peer reads - is identical either way (it lands in the same octet under either octet order), so there is no interop consequence. **Upstream**: candidate `packethacking/ax25spec` issue (Fig 4.6 ABM byte should be `0x21`, not `0x22`); flagged for Tom, not filed here. |

## Packet.Aprs

Rewritten 2026-09-25, when `Packet.Aprs` was replaced by a full APRS 1.2 codec ([plan §17](plan.md#17-amendment-log)). The spec is [APRS12c](https://github.com/wb2osz/aprsspec) (APRS12c wins over APRS101, [plan §13](plan.md#13-reference-shelf)), with *Understanding APRS Packets* (UAP) for the de facto rules and its catalogue of real-world errors.

- Every accommodation is a named flag on `AprsParseOptions`. `Lenient` has every flag on: the defect is accepted and the packet gets a `Warning` diagnostic naming it. `Strict` has every flag off: the defect is an `Error` and `Data` is `AprsUnrecognizedData`, or for a header defect the decode throws `AprsFormatException`. The parameterless decode methods use `Lenient`, as `Ax25ParseOptions` does.
- Each flag has a paired case in the conformance vectors (most in [`deviations.json`](https://github.com/packet-net/aprs-vectors/blob/main/cases/deviations.json)): `Lenient` accepts with a warning naming the defect, `Strict` gives the case's strict result (usually a rejection), and `tests/Packet.Aprs.Tests/Vectors` checks that turning off only that flag gives the strict result too. A test fails the build if a flag has no case, and another that `Strict` / `Lenient` are all-off / all-on.
- There are no peer presets. The old `Direwolf` and `AprsIs` presets were aliases of `Lenient` and were deleted rather than carried (plan §2.5): APRS-IS is the aggregate of every RF sender's quirks, so there is no narrower set to name, and the only flags that don't apply to APRS-IS text are the AX.25-address ones, which simply never fire there.
- Three flags are **interpretation** flags rather than acceptance flags. Switching one off rejects nothing; it stops an extra reading. With `RecognizeDataExtensionInComment` off, a late PHG stays in the comment. With `AllowPositionNotAtStart` off, the packet stays a non-APRS beacon. With `AllowMicEAltitudeAnywhere` off, a trailing `xxx}` stays in the comment.
- The encoder is strict in every case: it never writes anything APRS12c forbids, and throws `ArgumentException` naming the offending property.

### Pragmatic accommodations (`AprsParseOptions`)

Default: every flag on (`Lenient`); off in `Strict`. Share is the fraction of 3,078,983 full-feed APRS-IS packets (captured 2026-09-25/26, about ten hours) that needed the flag, from `tools/Packet.Aprs.Corpus stats`. Locations are under `src/Packet.Aprs/Internal/`.

| Flag | Location | Strict spec says | What we accept, and the real-world driver | Share |
|---|---|---|---|---|
| `AllowWeatherComment` | `CommentCodec`, `StatusCodec` | A complete weather report has no comment field (APRS12c §12, UAP §2.7.1). | Text after the weather data, kept as the comment. Almost every weather station appends a description or sensor readout. | 9.15% |
| `AllowIncompleteWeather` | `WeatherCodec` | Wind, gust and temperature are mandatory, as dots if unknown (APRS12c §12). | Reports missing some of them. Stations without a gust sensor omit `g`. | 0.92% |
| `AllowWindExtensionAfterCompressed` | `PositionCodec` | A compressed weather position carries wind in its cs bytes; no `DDD/SSS` follows (UAP §5.33). | A `DDD/SSS` after a compressed position. LoRa APRS trackers (`APLRG1`, `APLS01`). | 0.85% |
| `AllowMultipleUsedMarkers` | `Tnc2Codec` | Only the last used path entry carries `*` (UAP §5.30). | Several starred entries. Some IGates and DMR gateways mark every used entry. | 0.85% |
| `AllowNonStandardWeatherFieldWidths` | `WeatherCodec` | Fixed field widths: `t` 3, `h` 2, `b` 5, ... (APRS12c §12). | `t45`, `h070`, `h100`, `b...` from Ecowitt / ESP32 / AmbientCWOP gateways (UAP §5.31). The spec width is always tried first. | 0.51% |
| `AllowNonUtf8Text` | `Text` | Text is ASCII or UTF-8 (APRS12c §5). | Invalid UTF-8, read as Latin-1 per byte. Code page 437 degree signs, legacy Asian encodings, Kenwood 0xFF (UAP §5.10, §5.16, §5.25). | 0.42% |
| `AllowInvalidTimestamp` | `TimestampCodec`, `AprsTimestamp` | Timestamp fields in range (APRS12c §6). | `000000z` placeholders, `204140z` (a clock time with the DHM suffix). FAP also accepts these with a warning. | 0.32% |
| `AllowWindFieldsInPositionWeather` | `WeatherCodec` | Wind is the `DDD/SSS` extension in a position weather report (APRS12c §12). | `c180s000g000t068...` from ESP32 and Ecowitt gateway firmware. Decided where the extension belongs: a `c` with a value, wherever it comes before the wind is known. | 0.27% |
| `AllowIncompleteTelemetry` | `StatusCodec` | Five analog values and eight digital bits (APRS12c §13). | Fewer channels, or the bits omitted, from LoRa and SvxLink telemetry. | 0.23% |
| `RecognizeDataExtensionInComment` | `CommentCodec` | PHG / RNG / DFS go straight after the symbol; elsewhere they are free text (UAP §5.15). | PHG after other comment text, or after a compressed position (UI-View): the first well-formed one, so a malformed `PHG12` does not hide a later `PHG5132`. *Interpretation flag.* | 0.20% |
| `AllowMalformedTimestamp` | `InfoDecoder`, `ObjectCodec` | `/` and `@` reports and objects carry a 7-character timestamp (APRS12c §6). | Garbled (`@252041_`, `*111111Z`) or missing timestamps (UAP §5.8); the position either side is found and the timestamp dropped. | 0.11% |
| `AllowShortObjectName` | `ObjectCodec` | Object names are space-padded to 9 characters (APRS12c §11). | Shorter names. Hand-built object beacons. | 0.08% |
| `AllowMicEAltitudeAnywhere` | `MicECodec` | Mic-E `xxx}` altitude comes first in the status text (APRS12c §10). | Altitude elsewhere; several radios put it at the end. Looked for only after a PHG straight after the type code is lifted, so `0PH}` in `PHG3330PH}` is not one. *Interpretation flag.* | 0.06% |
| `AllowObjectWithoutTimestamp` | `ObjectCodec` | An object always has a timestamp (APRS12c §11). | None. Beacon texts, and two of the spec's own examples. | 0.04% |
| `AllowLowercaseHemisphere` | `PositionCodec` | `N S E W` are upper case (UAP §5.9). | Lower case. Hand-typed beacon texts. | 0.03% |
| `AllowOutOfRangeValues` | `PositionCodec`, `MicECodec`, `WeatherCodec` | Course, wind direction and DF bearing at most 360, humidity at most 100. | The value is dropped and the rest decoded (a DF bearing takes its whole `/BRG/NRQ` with it). Assorted firmware. | 0.03% |
| `AllowMissingSpaceAfterLocator` | `StatusCodec`, `MicECodec` | Text after a grid locator starts with a space (APRS12c §10, §16, UAP §5.17). | No space. APRSIS32 DX reports. | 0.02% |
| `AllowCompressionTypeReservedBits` | `PositionCodec` | The two high bits of the compression type byte are unused (APRS12c §9). | Set bits. UI-View32 compressed weather. | 0.01% |
| `AllowPositionNotAtStart` | `InfoDecoder` | The data type identifier is the first byte; the old TNC beacon rule allowing `!` anywhere in the first 40 characters was abandoned in 2012. | Old TNC beacon texts. FAP still applies the rule. *Interpretation flag.* | 0.01% |
| `AllowKenwoodFfPadding` | `MicECodec` | No stray bytes in Mic-E status text. | Kenwood TM-D710 0xFF bursts (UAP §5.10), removed from the status text only, once the destination and the nine fixed bytes have decoded; an 0xFF among those is out of range. | 0.01% |
| `AllowUnpaddedAddressee` | `MessageCodec` | Message addressees are padded to 9 characters (APRS12c §14). | Shorter addressees. Hand-built messages. | 0.01% |
| `AllowMessageIdOnAck` | `MessageCodec` | An ack carries only the ID it acknowledges (UAP §5.32). | A defective bot, `ack1348{4205`. | <0.01% |
| `AllowFreeTextCapabilities` | `CapabilitiesCodec` (`OtherCodecs`) | Station capabilities are `TOKEN` or `TOKEN=VALUE` items separated by commas (APRS12c §15). | Free text after `<` (a token that is empty or holds a space or control character, or a value with a control character), kept piece by piece as tokens: TNC ID beacons, a NODEAXIP announcement, aprsd start-up notices. Only U+0020 is trimmed as padding. | 0.01% |
| `AllowLetterGroupBulletin` | `MessageCodec` | A group bulletin is `BLN` + digit + name; an announcement is `BLN` + letter, no name (APRS12c §14). | `BLN` + letter + name (`BLNCNET`, `BLNALUX`) read as a group bulletin: net and club announcements from APRS PropView, direwolf and Microsat beacons. | 0.01% |
| `AllowBraceInMessageText` | `MessageCodec` | Message text excludes `{`, which starts the message ID (APRS12c §14). | A `{` not followed by a valid ID is kept as text: `cq{`, scripts sending `IPINFO={...}`, an iGate path appending signal reports after the ID. | <0.01% |
| `AllowInvalidAddresseeCharacters` | `MessageCodec` | The addressee is a 9-character field padded with trailing spaces (APRS12c §14). | A space or `:` inside it (`CA4NDW -7`, the BTECH UV-PRO's `QRX B-10`, RF bit errors). | <0.01% |
| `AllowDaoWithAmbiguity` | `CommentCodec` | Extra `!DAO!` precision contradicts position ambiguity. | Found in randomised testing; not yet in the corpus. | 0 |
| `StripTrailingLineBreaks` | `InfoDecoder` | No CR / LF at the end of the information field (APRS12c §5). | Kenwood acks, Yaesu comments (UAP §5.13, §5.26). IGates strip these before APRS-IS, so this appears on RF / KISS. | RF only |
| `AllowEmptyDestination` | `Tnc2Codec`, `Ax25Codec` | The destination is not empty. | Anytone radios send six spaces (UAP §5.2). | RF only |
| `AllowEmptyPathEntry` | `Tnc2Codec`, `Ax25Codec` | No empty digipeater addresses. | An old TNC-2 EPROM (UAP §5.6). | RF only |
| `AllowNulPaddedAddress` | `Ax25Codec` | AX.25 addresses are padded with spaces (UAP §5.29). | NUL padding, from an unnamed AX.25 implementation. | AX.25 only |
| `AllowInvalidAx25AddressCharacters` | `Ax25Codec` | AX.25 addresses are upper-case letters and digits (UAP §1.1). | Lower-case callsigns. | AX.25 only |

`Strict` accepts 88.1% of the captured packets; the first two rows rescue most of the rest.

### Spec interpretations (not pragmatic)

Where APRS12c itself tells receivers to accept something, it is accepted in both modes and is not a flag: message text over 67 characters, variable-width or decimal telemetry values, the AX.25 C bits, lower-case Maidenhead letters on receive, UTF-8 in free text, and a leading `/` or space delimiter before free text (§18). Where the spec is ambiguous or contradicts itself (the wind speed unit in a weather report's `DDD/SSS`, which point an ambiguous position reports, compressed rounding, errata in its own examples), the decision and the reasoning are in [`interpretations.md`](https://github.com/packet-net/aprs-vectors/blob/main/interpretations.md).

The three flags of the codec this one replaced are gone because APRS12c made each of them spec behaviour rather than pragmatism: `AllowNonAsciiStatusText` (APRS12c §16 allows "any printable ASCII or UTF-8 characters" in status text), `AllowNonIntegerTelemetry` (APRS12c §13 allows variable-width and decimal values) and `AllowMicELegacyDtiBytes` (the Rev 0 `0x1C` / `0x1D` data types decode with an `Info` diagnostic, `ObsoleteFormat`, as the spec still documents them). The permissive `AprsCallsign` type is replaced by `AprsAddress`, which holds any TNC2 address as written and reports `IsAx25`; `AprsAddress.TryGetCallsign` converts to the strict `Packet.Core.Callsign` for the AX.25 layer, and outbound AX.25 encoding refuses a non-AX.25 address.

### Not tolerated

Left as errors, because the data can't be recovered without guessing:

- Latitudes and longitudes with non-digits or wrong widths (`4232.02N/0135.07E`, `003-0.00W`).
- Symbol tables other than `/ \ 0-9 A-Z` in uncompressed positions (`=3350.45Nh12026.63E#`). Lower-case tables are not defined anywhere.
- Timestamps of the wrong shape where no position can be found either side of them.
- Telemetry values that are not numbers: an optional `-`, digits and a decimal point, with no `+`, spaces or NUL. (An `EQNS.` coefficient that is not a finite number makes the message a plain one.)
- Raw NMEA sentences whose `*hh` checksum doesn't match: the sentence is corrupt (NMEA 0183), and Ham::APRS::FAP rejects it too. See [`interpretations.md`](https://github.com/packet-net/aprs-vectors/blob/main/interpretations.md#raw-nmea-with-a-checksum-that-doesnt-match).
- Text after `$` that is not an NMEA 0183 sentence: no address field (five upper-case letters or digits, or `P` and three or more), bytes outside printable ASCII, or a `*` not followed by two hex digits. Text after a sentence's checksum is its comment. See [`interpretations.md`](https://github.com/packet-net/aprs-vectors/blob/main/interpretations.md#what--text-is-an-nmea-sentence).
- Addresses in a TNC2 header that are not 1-9 letters, digits or `-`. Inside a third-party packet the source may be any 1-9 printable ASCII characters other than `>` and `:` (APRS12c §17), and a defect the inner header may tolerate is decoded leniently but makes a strict decode `invalid-third-party`.
- General query footprints beyond 90 or 180 degrees, or whose radius is not exactly 4 digits, and query types that are not upper-case letters; Agrelo DF reports with anything after the quality digit.

## Packet.NetRom (full vanilla L3+L4 stack)

NET/ROM has **no single normative standard** - the closest thing to
canonical is the original protocol appendix, and in practice
**G8BPQ/LinBPQ is the de-facto reference** (XRouter and the Linux
kernel `netrom` family diverge). So this is the trap the project's
whole "don't take an implementation as the spec" discipline exists for.
`Packet.NetRom` is faithful to the canonical appendix by default, and
every accommodation is a named flag/knob - `NetRomParseOptions` for the
wire parse, `NetRomRoutingOptions` for route maintenance, and
`NetRomCircuitOptions` for the L4 transport - never a silent
BPQ-/XRouter-ism. Default-on parse flags are chosen because NODES ingest
is promiscuous read-only consumption of third-party broadcasts, where
resilience beats rejecting a stray byte; the **outbound** paths (NODES
origination via `NodesBroadcastBuilder`, the L4 circuit datagrams) stay
strictly spec-faithful - we never emit a frame that violates the
canonical format.

### Pragmatic accommodations (wire parse - `NetRomParseOptions`)

| Location | What we accept | Strict (canonical appendix) says | Driver | Flag name | Default |
|---|---|---|---|---|---|
| `NodesBroadcast.TryParse` | A routing-info region whose length isn't an exact multiple of 21 bytes: parse the whole entries, ignore a short remainder | Canonical NODES dumps emit only whole 21-byte entries; a remainder is trailing pad or truncation | Real nodes (BPQ included) pad the final UI frame of a multi-frame dump; a noisy RF link clips the tail. Dropping every learned route over a stray tail is hostile | `AllowTrailingPartialEntry` | `true` |
| `NodesBroadcast.TryParse` | A broadcast carrying zero destination entries (signature + 6-byte sender alias only, info field exactly 7 B) | The appendix frames the entry list as "repeated up to 11 times" - zero is in range, but a contentless broadcast carries no routes | XRouter (PN0XRT, the interop bed's reference node) broadcasts a **header-only** NODES on its cadence regardless of table contents - observed on the wire | `AllowEmptyDestinationList` | `true` |

The parameterless `TryParse` overload uses `NetRomParseOptions.Lenient`
(both flags on) for promiscuous ingest. `NetRomParseOptions.Strict`
turns both off (whole entries + at least one entry required). `Bpq`
and `Xrouter` presets currently equal `Lenient`; XRouter's notable
divergence is the **quality** it advertises (its RTT→quality is
deliberately lower - the "British notion of quality"), which is a
routing-table concern, not a wire-parse one - the bytes parse the same.

### Route-maintenance knobs (not pragmatism - configurable canonical defaults; `NetRomRoutingOptions`)

These exist because the canonical *defaults* are agreed (OBSINIT 6,
three routes/destination, the multiplicative quality formula) but the
*floors and caps* vary per real node (BPQ's per-port MINQUAL, XRouter's
lower qualities). They default to the canonical/most-interoperable
value and are operator-overridable via the node's `netRom:` config:
`DefaultNeighbourQuality` (192), `MinQuality` (0 - keep everything above
zero), `ObsoleteInitial` (6), `ObsoleteMinimum` (4 - OBSMIN, the
advertise-gate: a faded route stops being advertised before it is purged
at 0), `MaxRoutesPerDestination` (3), `MaxDestinations` (1024 - a
memory-safety cap, not a NET/ROM concept). The trivial-loop guard
(advertised best-neighbour == us → quality 0 → never kept) and the
"quality-0 is never usable" rule are correctness features, always on,
independent of the floor.

### L4 transport knobs (not pragmatism - configurable de-facto defaults; `NetRomCircuitOptions`)

The L4 circuit transport (`NetRomCircuit` / `CircuitManager`) is
hand-written (no SDL, no normative state machine) with a textbook
sliding-window FSM. The canonical *message set* (the six opcodes + the
choke/NAK/more-follows flags) is universal and not configurable; the
*timers, window, retries, and TTL* come from the de-facto reference
(BPQ's `L4*` knobs / the Linux `transport_*` tunables) and so are named
knobs defaulted to a widely-interoperable value, operator-overridable via
the node's `netRom:` config: `WindowSize` (4 - `L4WINDOW`; negotiated
down to the responder's ceiling), `RetransmitTimeout` (5 s - `L4TIMEOUT`),
`MaxRetries` (3 - `L4RETRIES`), `TimeToLive` (25 - `L3TIMETOLIVE`, the L3
hop limit), `FragmentSize` (236 - the canonical 256 − 20 header maximum),
`ChokeThreshold` (0 - the receiver self-chokes only when a host can stall
its reader; the node bridge drains synchronously). The 8-bit sequence
space (window ≤ 127) is canonical, not a knob.

### Connect Request info field - canonical layout, wire-verified vs LinBPQ (`ConnectRequestInfo`)

The one transport message with a structured info field is the **Connect
Request** (opcode 0x01): it carries the *proposed send-window* and the
*originating user + originating node* callsigns end-to-end. The canonical
NET/ROM appendix puts all three in the **info field** - `[window:1]
[origuser:7][orignode:7]` (15 octets), the callsigns AX.25-shifted — and
the 5-octet transport header's TX/RX-sequence slots are 0 on a connect.
This is **not pragmatism**: it is the spec-faithful, single, canonical
layout, with one source of truth (`ConnectRequestInfo.Build`/`TryParse`)
used by both the sender (`NetRomCircuit.SendConnectRequest`) and the
inbound demux (`CircuitManager.MintInbound`).

It is recorded here because it was **verified on the wire against a real
LinBPQ 6.0.25.23** (the #308 interop follow-up; now asserted frame-perfectly
over AXUDP in `NetRomL4CircuitViaAxudp` - the original net-sim
`NetRomL4CircuitViaNetsim` was re-homed to the modem-less Tier-2 transport,
see docs/plan.md §7) and because it *corrected an earlier divergence*:
`NetRomCircuit` had
placed the proposed window in the transport-header TX byte (with the
callsigns at info offset 0). BPQ originates `[window][user][node]` + a
2-octet BPQ extension (a real `PN0TST` connect on the wire was `04
A09C60A8A6A860 A09C60A8A6A860 3C00`) and reads the same shape inbound; it
*accepted* our old framing (the mis-placed window only mis-set the
negotiated window), but we mis-read BPQ's originating user (empty) and
proposed window (0 → default) until the fix. `TryParse` tolerates a peer's
trailing extension octets beyond the canonical 15 (BPQ's `3C00`).
Construction stays strict - we always emit the canonical 15-octet form.

### TX-bearing behaviours are opt-in (safe-by-default, not pragmatism)

NODES origination (`netRom.broadcast`) and the routing role
(`netRom.routing`, the single 3-state successor to the old `connect` +
`forward` bools) default **off** / `none`. This is not a spec
accommodation - a stock node *hears* NET/ROM (the read-only table, on by
default, harmless) but does not *transmit* NODES or open
interlinks/circuits until the operator opts in (`routing: endpoint` for
our own circuits, `routing: transit` for the full router). Transmitting
on a shared RF channel and opening
sessions to neighbours are operator decisions; defaulting them off keeps
a freshly-installed node from injecting traffic onto the air or the
network without intent.

NODES origination is also opt-in **per port** (`nodesBroadcast`, default
off, #929): `netRom.broadcast` is the node-wide master, and the broadcast
goes out only on ports that set `nodesBroadcast: true`, so a slow shared
channel can be kept free of it. Hearing NODES stays on for every port.

### Interop fixture (de-facto, documented - not baked into the library)

The interop bed nudges the reference nodes to broadcast NODES promptly
for the read-only ingest test, in the docker fixtures (not the library):
`docker/xrouter/XROUTER.CFG` and `docker/linbpq/bpq32.cfg` both pin
`NODESINTERVAL=1` (the 1-minute minimum). With it pinned, XRouter
broadcasts on a steady ~75 s cadence (measured); LinBPQ broadcasts only
when its table is non-empty, which on the deliberately-isolated netsim
topology it never is, so the test asserts the reliable XRouter ingest
and records BPQ opportunistically. This is fixture tuning, openly
documented in those files - the parser is not specialised to either node.

## Summary table: flags × presets

The presets we agreed to seed are `Strict`, `Bpq`, `Xrouter`,
`Direwolf`, and `AprsIs`. Mapping the AX.25-layer flags found above
(`AprsParseOptions` has only `Strict` and `Lenient`; see Packet.Aprs):

| Flag | `Strict` | `Bpq` | `Xrouter` | `Direwolf` | `AprsIs` |
|---|:-:|:-:|:-:|:-:|:-:|
| `AllowEmptyCallsignBase` | ✗ | ✓ | ? | ? | ? |
| `AllowInfoOnSupervisoryFrames` | ✗ | ✓ | ? | ? | n/a |

`?` = not yet verified for that implementation (needs a targeted
corpus or a test against the live container before we commit).
`n/a` = flag doesn't apply to that source (APRS-IS carries no S frames).

`Xrouter` is mostly TBD - we don't have a corpus of frames emitted
by Xrouter yet. Seed it as a copy of `Strict` and let it grow as we
discover specific quirks during interop testing.

## Node surface: per-port `compat:` (#366, 2026-06-10)

The AX.25-layer flags and presets above are **operator-reachable at the node** via a per-port `compat:` block in the node config (and a preset dropdown in the web UI's port editor): `compat.preset` names one of `strict | lenient | bpq | xrouter | direwolf`, the three AX.25 flags (`allowEmptyCallsignBase`, `allowInfoOnSupervisoryFrames`, `allowCommandFrameAsResponse`) can be overridden individually on top of the preset (explicit wins), and `compat.quirks` selects the `Ax25SessionQuirks` set (`default | strictly-faithful`) for sessions on that port. Absent `compat:` = `Lenient` + `Default` - the node's historical behaviour. The mapping authority is `Packet.Node.Core.Configuration.Ax25CompatPresets`; resolution is per-port so an operator matches each port to its neighbour (a BPQ-facing port runs `bpq`, a clean v2.2 link can run `strict`). A frame the resolved options reject is dropped before the monitor trace and session dispatch - a strict port is deaf to it end-to-end. Changes apply live (no port restart): parse options from the next inbound frame, quirks for newly-built sessions.

## Node surface: per-port `link:` dial policy (#724, 2026-08-17) - not a library flag

A peer that **ignores** a SABME rather than rejecting it is the one v2.2 interop case the engine deliberately cannot handle: FRMR and DM degrade to v2.0 inside the SDL (`Ax25Spec45` / `Ax25Spec48`), but AX.25 v2.2 section 6.3.1 mandates no silent fallback, so a dial that draws no answer at all can only exhaust its budget. That is not a parse leniency and it is not a session quirk; it is a *dial policy*, and the node is where it belongs.

`PortConfig.link` (`Packet.Node.Core.Configuration.PortLinkConfig`) makes it a named per-port setting: `dial: auto | v22 | v20` and `preConnectXid: auto | on | off`, absent = all-auto = the node's historical behaviour. `v20` is the declaration for a BPQ / LinBPQ or older-TNC-facing port. Under `auto`, `Ax25OutboundConnector` degrades once, and only on the unambiguous evidence: the dialled peer sent back not one frame during the whole attempt (watched on the port's frame trace - the exception type alone cannot separate this from a DM refusal, because the SDL's give-up at `RC == N2` surfaces as the same teardown). It then records the negative in `PeerCapabilityCache` and retries mod-8 on the same cached session, so the first connect still succeeds and later ones lead with a SABM.

**No library flag and no widened listener surface**, so the ax25-ts parity check is untouched: the policy is projected onto the two existing, already-parity-tracked `Ax25ListenerOptions` members (`PreferExtendedConnect`, `PreConnectXidNegotiatesSrej`), which the node previously never set from config. An engine-side quick silent-fallback quirk remains a separate future item, and would need its TS leg.

## Listener routing at the session modulo (#696, 2026-08-16) - not a leniency

The inbound pump must parse a frame before it can route it, and it cannot know the session modulo until it has routed, so its routing parse is **modulo-8**. That reads an extended (mod-128) I frame acceptably - the second control octet lands on the PID - but an extended **supervisory** frame's second control octet looks like an information field on an S frame, which §3.5 does not permit. `Ax25Frame.TryParse` therefore rejected the whole frame whenever `AllowInfoOnSupervisoryFrames` was off, i.e. under `Strict` (and `Xrouter`, which is a copy of `Strict`). SABME and UA are U frames, one octet in both modes, so a v2.2 link came **up** on such a port and then had every RR / RNR / REJ / SREJ dropped before trace and dispatch. `Lenient` was unaffected: it captured the second octet as info and `ReparseAtSessionModulo` fixed the reading once the session was matched.

The fix is in the routing, not in the options: on a failed modulo-8 parse the pump retries at modulo-128 and accepts that reading **only when the address pair already has a cached session with `IsExtended` set**. So it is not a widening of what a strict port accepts from the world - the frames it now admits are exactly those whose second control octet genuinely is a control octet, on a link this station itself negotiated to mod-128. A mod-8 link's frames are untouched (they parse at modulo-8 or not at all), and a strict port stays deaf to a malformed S frame from any peer it has no extended link with. **No flag, no preset change, no ax25-ts parity surface** - the paired tests are `Ax25ListenerExtendedSupervisoryRoutingTests` (Strict + SABME + extended RR delivered; Strict with no extended session still deaf; the mod-8 link unchanged; Lenient unchanged).

## What's not in scope of this audit

- The session machine (`Packet.Ax25.Session`) - strictness questions
  there belong to the dispatcher / SDL transcription work, not to
  parsing. Re-audit once figc4.7 is transcribed.
- The KISS layer (`Packet.Kiss`) - the framing is a transport
  protocol, not AX.25. ACKMODE / multi-drop KISS extensions are
  separately specified (`docs/plan.md` references).
- Outbound frame construction - `Callsign` strict constructor /
  `Ax25Frame.Ui()` etc. are the production path; we want these to
  stay strict so we never produce non-spec frames.

## Next steps

1. **Options shape** (next PR): introduce `Ax25ParseOptions` and
   `AprsParseOptions` records with the flags listed above, plus the
   five preset static factories. Add the types but don't wire them
   in yet so the PR is small and reviewable.
2. **Retrofit `Packet.Core`**: lift `AllowEmptyCallsignBase` into
   `Ax25Address.Read(span, options)` and have the parameterless
   overload use the current lenient default.
3. **Retrofit `Packet.Ax25`**: lift `AllowInfoOnSupervisoryFrames`
   into `Ax25Frame.TryParse(span, options, out frame)`.
4. **Retrofit `Packet.Aprs`**: the three flags above + thread
   options through `TryDecode` overloads on each decoder. (Done
   2026-05-14; superseded 2026-09-25 by the replacement codec's own
   inventory in the Packet.Aprs section.)
5. **Verify the `?` cells**: once `Xrouter` and `Direwolf` AX.25-layer
   coverage is on, run targeted tests to populate the
   `AllowEmptyCallsignBase` and `AllowInfoOnSupervisoryFrames`
   columns for those presets.
6. **CLAUDE.md update**: codify the rule "when accepting something
   the strict spec doesn't require, surface a named flag - don't
   silently widen the parser".

## Session quirks (SDL-figure deviations - `Ax25SessionQuirks`)

Distinct from the wire-parse pragmatism above: these are *session-layer* deviations from the AX.25 SDL **figures**, used where a figure is a confirmed upstream spec **defect**. The SDL tables (`Packet.Ax25.Sdl`, from `packet-net/ax25sdl`) stay faithful to the published figures - defects and all - so the canonical transcription tracks the in-progress draft; the runtime corrects provable figure errors here, behind named flags. Each flag is named `Ax25Spec<issue>…` after the `packethacking/ax25spec` issue it works around (greppable, removable once the spec is fixed). The default preset is spec-correct (quirks on); `Ax25SessionQuirks.StrictlyFaithful` runs the figures exactly as drawn for conformance testing.

| Flag | What the figure draws | Correct behaviour | Evidence | Default | Remove when |
|---|---|---|---|---|---|
| ~~`Ax25Spec38SrejSelectiveRetransmit`~~ | *(retired 2026-08-03)* | figc4.5 SREJ-received drew a generic "Push frame onto queue" + go-back-N "Invoke Retransmission"; the quirk rewrote that into the figc4.4 single-frame selective retransmit. **`ax25sdl` 0.10.2 ships the corrected figc4.5** (ax25sdl#78 ← ax25spec#65), which does single-frame selective natively on all four SREJ paths - so the workaround became inert (neither verb it acted on survives in the tables) and was removed with its synthetic tests. The behaviour it protected is unchanged and now covered end-to-end by `DataLinkSrejUnderLossTests` against the real tables. Its "remove when" condition (packet.net#227) is met. | - | - | done |
| ~~`Ax25Spec40DiscardOutOfWindowIFrames`~~ | *(retired 2026-09-10)* | figc4.4/figc4.5's out-of-sequence `I_received` arm had no receive-window guard, so a duplicate of an already-acknowledged frame was SREJ'd or REJ'd; with an empty sender queue that SREJ names a frame that will never exist, nothing clears it and §4.4.4 re-sends it on every poll (observed on air against BPQ 6.0.24.79, 2026-09-09). The quirk OR'd the out-of-window test into the figure's own `reject_exception` decision. **`ax25sdl` 0.11.0 ships the corrected figures** (ax25sdl#81 <- ax25spec#40), which draw the test natively as a `V(r) < N(s) < V(r) + k?` decision ahead of the reject-exception/SREJ split, so the workaround was removed and the atom bound instead. Behaviour is unchanged: the same conformance and adversarial properties pass across the retirement, which is the proof the quirk was faithful. | - | - | done |
| `Ax25Spec48DmRejectionDegradesToV20` | figc4.6 (AwaitingV22Connection) DM-received: F=0 (`t11_dm_received_no`) drops passively to AwaitingConnection; **F=1 (`t11_dm_received_yes`) tears down to Disconnected** as a §975 refusal, **no fallback** - so a v2.2-preferred connect against a peer that DMs our polled SABME (P=1, answered F=1) dies with `IsExtended` stuck true. | A DM in AwaitingV22Connection (either F-branch) means "peer can't do v2.2": force version 2.0 and re-establish via SABM (run figc4.6's own `t14_frmr_received` v2.0-fallback action chain), the DM analogue of the FRMR fallback (`Ax25Spec45`). Scoped to the extended-connect state - a DM to a subsequent SABM in AwaitingConnection stays a genuine refusal → Disconnected. | A DM is the unambiguous "no v2.2" signal (the peer doesn't recognise SABME); a peer that DMs our *polled* SABME (P=1) answers F=1 (so XRouter hits the teardown branch). **Verified on the wire**: XRouter answers our SABME(P=1) with DM(F=1) → figc4.6 routes to Disconnected (packet.net interop `XrouterViaNetsimExtendedMode`). De-facto: direwolf's author degrades rather than honour the figure-literal figc4.6 teardown. **Upstream: [packethacking/ax25spec#48](https://github.com/packethacking/ax25spec/issues/48)** (filed). | `true` | ax25sdl ships a corrected figc4.6 (DM-degrades-to-v2.0) |

(The figc4.4/4.6/4.7 figure-defect quirks `Ax25Spec41/42/43/44/45/46` and, since the move to the AX.25 2.3 tables (`Packet.Ax25.Sdl` 0.14.0), the management data-link quirks `Ax25Spec126MdlRetryCountIsOneCounter` (ax25spec#126), `Ax25Spec127MdlRetryStaysNegotiating` (ax25spec#127), `Ax25Spec128MdlFrmrStopsTm201` (ax25spec#128) and `Ax25Spec132MdlAnswersXidCommandWhileNegotiating` (ax25spec#132), on figures C5.1 and C5.2, follow the identical pattern and live on the same `Ax25SessionQuirks` record - see the XML docs there and the §17 amendment log; not all are tabulated above. `Ax25Spec47TimerRecoveryDrainAdvancesVR` is retired: ax25sdl 0.14.0 carries the corrected figc4.5 drain.)

## De-facto-interop session quirks (wire-format, not figure defects - `Ax25SessionQuirks`)

A second flavour of `Ax25SessionQuirks` flag: where the published spec is genuinely **ambiguous or silent** about a wire format and a single real implementation establishes the de-facto answer. These are **not** tied to a filed `ax25spec` figure-defect issue, so they do **not** take the `Ax25Spec<NN>` prefix - name them descriptively. Like the figure-defect quirks they default **on** (interoperate out of the box) and turn **off** under `Ax25SessionQuirks.StrictlyFaithful` (reproduce the spec-literal reading).

Since 2026-09-29 every `Ax25SessionQuirks` property named after a `packethacking/ax25spec` issue also carries `[Ax25SpecIssue(N)]`, the reference in the code; `Ax25SessionQuirksSpecIssueTests` checks the name, the attribute and the rows here agree, so this document and the code cannot drift apart on which issue a quirk answers to.

| Flag | Spec-literal reading | De-facto (default-on) behaviour | Evidence | Default | Notes |
|---|---|---|---|---|---|
| `SegmentFirstCarriesL3Pid` | §6.6 segmentation, AX.25 v2.2 Figure 6.2: a segmented I-frame's info field is the 0x08 segmented-PID octet + a single `FXXXXXXX` F/X octet, then data - **no field for the original Layer-3 PID**, so figure-literal reassembly delivers `PidNoLayer3` (0xF0) and the L3 PID is lost across the series. | The **first** segment carries an extra **inner-PID octet** (the original L3 PID) between the F/X octet and the data - `[F/X][inner-PID][data]` first, `[F/X][data]` subsequent; the inner octet counts toward the budget (first segment holds N1−2 data, subsequent N1−1, via `DIVROUNDUP(len+1, N1−1)`). The reassembler reads it back and delivers the payload with its **original L3 PID**. Interoperates with Dire Wolf out of the box *and* fixes the figure-literal PID-loss limitation. | §6.6 prose ("a two-octet header") admits both readings; **Dire Wolf (WB2OSZ) - the only known v2.2 segmenter** - takes the inner-PID reading (`ax25_link.c` `dl_data_request` ~L1330-1410 first-segment `[F/X][original_pid][data]` + `dl_data_indication` reassembler ~L2010-2030 `ra_buff->pid = data[1]`). Verified byte-exact against its own worked example (N1=4, "ABCDEF", PID 0xF0 → `82 F0 41 42` / `01 43 44 45` / `00 46`) **and** on the wire round-trip both directions via the #177 docker stack (`DirewolfMod128Interop` case d). | `true` | Not a figure-defect - no `ax25spec` issue filed. The underlying spec gap (Figure 6.2 / §6.6 two-octet header drops the L3 PID; Dire Wolf fills it non-standardly) is a candidate ax25spec clarification (Tom's call). `StrictlyFaithful` = off → figure-literal `[F/X][data]`, reassembled as `PidNoLayer3`. |

## AXUDP / AXIP-over-IP FCS framing (transport-config, not parser-leniency - and no longer a *choice*)

Strictly this is a **transport-config** matter, not an `Ax25ParseOptions`/`AprsParseOptions` parser-leniency one (the AX.25 parser never sees the FCS - `AxudpSocket` strips it before the listener parses), so it lives in the AXUDP code + interop tests, not in a `…ParseOptions` flag. It is captured here because the **de-facto-survey discipline is exactly the same** (§2: "any implementation is an interop target, not reference truth; survey the real ones"), and the surrounding docstrings point here for the citation trail.

**There is no strict-vs-pragmatic *choice* left here: AXUDP unconditionally carries the 2-octet AX.25 FCS.** This section is now a record of *why* the FCS is mandatory (the de-facto survey below), not of a toggle. The history: PR #299 added the AXUDP transport (`AxudpKissModem` over `AxudpSocket`) defaulting **FCS-off** "for a pdn↔pdn tunnel", on a (wrong) belief that FCS-less "matches BPQAXIP". #301 source-verified that BPQAXIP/UDP actually *requires* the FCS and fixed the docs. #304 ran the citation survey, found FCS-less matches **no** real implementation, and flipped the default to FCS-on - but kept `IncludeFcs` as a "non-standard pdn↔pdn opt-out". **This PR removed that opt-out entirely**: it interoperated with nothing (a self-only wire format), so it was dead weight and a footgun. `AxudpSocket.SendAsync` now always appends the FCS and `AxudpSocket.ReceiveAsync` always strips + validates it (dropping a bad-FCS datagram, as the real peers do); `AxudpKissModem` and `AxudpTransport` no longer carry an FCS flag.

**Verdict (the survey that justifies "mandatory"): FCS-less was a pdn-invented, self-only wire format. Every real AXIP/AXUDP implementation surveyed mandates the 2-octet AX.25 FCS; none omits it or offers an FCS-less mode.** All surveyed peers compute the **identical** CRC (poly 0x1021, init 0xffff, final ^0xffff, **low byte first** on the wire, good residue `0xf0b8`) - byte-for-byte our `Packet.Core.Crc16Ccitt` - so the FCSes interoperate exactly.

### De-facto survey (the citations)

| Implementation | FCS in the UDP/IP payload? | Configurable? | Default | Citation |
|---|---|---|---|---|
| **RFC 1226** ("Internet Protocol Encapsulation of AX.25 Frames", Kantor, 1991) - the AX.25-over-IP standard | **Included (mandatory).** HDLC flags + zero-stuffing omitted; FCS kept. | No | n/a (normative) | "The 16-bit CRC-CCITT frame check sequence (normally generated by the HDLC transmission hardware) is included." - <https://www.rfc-editor.org/rfc/rfc1226> §"The AX.25…Protocol" |
| **rfc1226-bis** (Learmonth, modern revision draft) | **Included (mandatory).** "encapsulated unaltered" aside from removing HDLC framing. No omit option. | No | n/a (normative) | "The CRC-16-CCITT frame check sequence (normally generated by the HDLC transmission hardware) is included trailing the information field." - `draft-learmonth-intarea-rfc1226-bis-00` |
| **ax25ipd** (the classic Linux AXIP daemon, `ax25-apps`) - *the key data point* | **Included (mandatory), both directions.** TX appends unconditionally; RX drops a datagram whose FCS residue ≠ `0xf0b8`. | **No** - there is no `crc` config keyword (route flags are only `b`/`d`); the FCS is hard-coded. | FCS-on (only mode) | `process.c`: `from_kiss()` calls `add_crc(buf,l)` unconditionally (L113/L124) before `send_ip`; `from_ip()` does `if (!ok_crc(buf,l)) { …dumped - CRC incorrect!…return; } l -= 2;` (L154-159). `crc.c`: `compute_crc` init `0xffff` ^`0xffff`; `ok_crc` checks `== 0xf0b8` (PPPGOODFCS). Comment L48: "the AX25 frame from kiss does not include the CRC bytes. These are computed by this routine". README/RFC1226 embed: "The standard CRC is computed, tacked onto the [frame] … frames … from the IP interface have the CRC checked and removed." (`eblanton/ax25-apps` @ 52056a0; man page `ax25ipd.conf(5)` route flags = `b`,`d` only - <https://www.mankier.com/5/ax25ipd.conf>) |
| **LinBPQ BPQAXIP** (over UDP) | **Included (mandatory), both directions.** | **No** - no per-MAP "no CRC" knob. | FCS-on (only mode) | `bpqaxip.c` (LinBPQ 6.0.25.23): UDP RX `crc = compute_crc(&rxbuff[0], len); if (crc == 0xf0b8) {len-=2;…} else …"BPQAXIP Invalid CRC"` (L498-576); proto-93 RX identical at offset `[20]` past the IP header (L395-461); TX `crc=compute_crc(&buff->DEST[0], txlen-2); crc ^= 0xffff; …[low][high]` (L619-623). Confirmed on the wire in `LinbpqViaAxudpConnectedMode` (#301). |
| **XRouter** (G8PZT) AXUDP | **Included (required).** | (Unknown knob; treats FCS-less as "non-AXUDP".) | FCS-on | "XRouter requires FCS on AXUDP frames ('AXUDP with CRC' per its docs). Frames without a trailing CRC-16 are counted as 'other non-AXUDP ignored'." (plan §17 2026-05-12; on-the-wire `XrouterAxudpInterop.Sends_A_UI_Frame_With_Fcs…` - FCS-less rejected, FCS-bearing counted "valid AXUDP received"). |
| **JNOS** axip/axudp | **Included** (RFC-1226-based encapsulation; `attach axip|axudp`). | - | FCS-on | RFC-1226 lineage; AX.25-HOWTO §"AX.25 over IP" - <https://tldp.org/HOWTO/AX25-HOWTO/x2141.html> |
| **Linux kernel `ax25_ip.c`** | n/a - it's **IP-over-AX.25** (the reverse: IP packets inside AX.25 UI frames, ETH_P_AX25), *not* AXIP/AXUDP. AXIP framing on Linux is done in userspace by `ax25ipd`, not the kernel. | n/a | n/a | `linux .../net/ax25/ax25_ip.c` `ax25_hard_header` - "Shove an AX.25 UI header on an IP packet". |
| **Dire Wolf / soundmodem** | n/a - **no AXIP/AXUDP at all.** Dire Wolf speaks KISS (serial/TCP) + AGW only; not an AXIP peer. | n/a | n/a | `ax25-impls/direwolf/src` - no `axip`/`axudp`/`protocol 93`/`rfc1226` references (exhaustive grep). |
| **pdn (`Packet.Axudp`/`AxudpKissModem`)** | **Included, unconditional.** The FCS is part of the wire format - there is no FCS-less form (the self-only opt-out was removed). | **No** - no knob; the FCS is always present, matching every real peer. | FCS-on (only mode) | `AxudpSocket.SendAsync` always `frame.ToBytesWithFcs()`; `AxudpSocket.ReceiveAsync` always strips + validates (drops a bad-FCS datagram); `AxudpKissModem` / `AxudpTransport` carry no FCS flag. |

### Removal of the FCS-less opt-out

There is no flag here any more. #304 left `IncludeFcs` (default `true`) as a "non-standard pdn↔pdn opt-out"; this PR **removed it** because the survey above is conclusive that the FCS-less form interoperates with **nothing** - even a symmetric pdn↔pdn tunnel gains nothing from omitting the FCS, while the flag is a footgun (flip it and you silently stop talking to every real peer, and an unstripped FCS tail makes `Ax25Frame.TryParse` reject an S-frame's RR/RNR ack and break connected mode). Per §2.5 (no backwards-compatibility ballast until v1) the removal is clean: the `IncludeFcs` field, the `AxudpKissModem`/`AxudpSocket.SendAsync` ctor/send params, and the YAML `includeFcs:` key handling are all gone. A pre-removal config carrying a stale `includeFcs:` key still loads - the transport YAML converter reads only the fields it knows, so the stale key is ignored, not a parse error (pinned by `NodeConfigYamlTests.Axudp_tolerates_a_stale_includeFcs_key_from_a_pre_removal_config`).

The FCS-always behaviour is pinned by: `AxudpSocketTests` (send always appends the FCS low-byte-first; receive strips + validates; a bad-FCS datagram is dropped), `AxudpKissModemTests` (the adapter always emits the FCS and surfaces a clean FCS-stripped body), the pdn↔pdn `AxudpNodeToNodeIntegrationTests` (FCS now unconditional, RR/RNR acks survive the strip), and the on-the-wire BPQ guard `LinbpqViaAxudpConnectedMode.FcsLess_Sabm_IsDropped_FcsBearing_Sabm_GetsUa` (`Category=Interop`: an FCS-less datagram gets no reply from BPQ, an FCS-bearing one gets a UA).
