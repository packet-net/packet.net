# 11. Program your Tait from the panel

A Tait TM8100 / TM8200 arrives from its commercial life programmed for somebody
else's network - the wrong frequency, the wrong channel list, and none of the
data-mode settings PDN wants. Traditionally that means the Windows CPS, a copy of
the right programming database, and a Windows machine near the radio.

You don't need any of that. **Edit the port → Program a Tait radio** writes the radio's
codeplug over a programming lead, from the node, in a browser.

There is a **Read from radio** button next to it that does the read half only: it
tells you what the radio is set to now and fills the form in from it, and writes
nothing. If you are not sure what is in a radio, start there.

> [!IMPORTANT]
> Programming is a **write to your radio's memory**, and by default it is not a
> partial one: the radio's channel list is replaced by the single channel you type.
> Read [What it changes](#what-it-changes) before you press the button.

## What you need

- A Tait TM8100 / TM8200 with a **programming lead in its microphone socket**, on a
  USB port of the node. The radio can only be programmed through that socket. If PDN
  already controls the radio through it (see [1. Attach a radio](01-attach-a-radio.md)),
  that lead does both jobs; otherwise plug one in for the occasion.
- A **saved port** for the radio, with its modem on this machine. It does not need
  Radio control: programming is what turns on the CCDI that Radio control uses.
- **Physical access to the radio**, because you may be asked to switch it off and
  on again. See [When you have to power-cycle it](#when-you-have-to-power-cycle-it).
- The **admin** scope in the panel.

The radio's codeplug database version has to be one the write path is validated
against (0094 or 0095 today). A radio on anything else is refused before a byte is
written, and says so.

## A board inside the radio (M9TWM CM108)

The board carries audio, PTT and CCDI, but the radio cannot be programmed through
it. Once:

1. Add the port (`ofdm-fm` or `soundmodem`) on the board's sound card and save it.
2. Plug a programming lead into the microphone socket.
3. **Edit → Program a Tait radio.** The lead is picked for you when it is the only
   free serial port. The board's own ports, `TaitInterface` and `TaitProgramming`,
   are listed but cannot be chosen: the radio obeys the programmer's reset there
   without ever programming, so it would restart over and over.
4. **Read from radio**, set the frequency, bandwidth and power, leave the profile on
   **pdn-internal**, and press **Program radio**.
5. On an `ofdm-fm` port, press **Turn on Radio control**, save the port, and unplug
   the lead. PDN now reads signal strength and carrier through the board.
6. Set the [sound levels](14-sound-levels.md).

## When you have to power-cycle it

PDN first tries the radio as it is, and asks for a power-cycle only if that fails:

- **CCDI on another connector, or off:** the microphone socket programs straight away.
- **CCDI on the microphone socket, with PDN controlling the radio through it:** PDN
  restarts the radio itself.
- **CCDI on the microphone socket, and PDN not using it:** the socket answers CCDI
  instead of the programmer, except for a moment as the radio starts. Switch it off
  and on when the panel says so.

## Doing it

1. **Ports → the port → Edit**, open **Program a Tait radio**, and check the
   **Programming lead**.
2. Optionally press **Read from radio** first. That runs everything below except
   the write, and comes back with every channel in the radio, where its CCDI, audio
   and PTT are connected, and its codeplug database version - with the form filled
   in from channel 1, ready to edit.
3. Type the **frequency**. Packet is simplex, so there is one box and it is both
   receive and transmit. Megahertz (`144.8125`) or hertz (`144812500`) are both
   accepted; the line under the box says back what the node made of it.
4. Pick the **bandwidth** - narrow (12.5 kHz) is normal for UK amateur packet -
   and the **transmit power** step. Leave **Delete them, leaving only this one**
   ticked unless you want the radio's other channels kept (see
   [What it changes](#what-it-changes)).
5. Pick a **pdn upgrade profile**, or *Don't apply one*:

   | Profile | What it writes |
   |---|---|
   | **Don't apply one** | Nothing. The radio's data and signalling settings are left exactly as they are - use this when the radio is already provisioned and you only want to move it to a different frequency. |
   | **pdn-basic** | Enables RSSI, PA temp, fwd/rev power, keying, carrier sense. Note: radio powers up in command mode and requires power cycle for future programming cycles. Five data fields: `CCDI Mode Allowed` on, `Powerup State` = command mode, `Output Progress Messages` on, the command-mode baud set to **28800**, and the data port on Mic. It also wires the modem to the auxiliary connector: audio taps R2 (receive) and T12 (transmit), AUX_GPI1 as External PTT 1 input, External PTT 1 transmitting Data from Audio Tap In, F1 as Squelch Override and the network Tx timer at 250 s. |
   | **pdn-extra** | Everything in pdn-basic (including the same audio, PTT, F1 and Tx-timer wiring), plus enables the radio's own FFSK and SDM modems for experimental features. Seven more data fields: transparent mode on (the [TNC-less link](06-tnc-less-tait-links.md)), `Ignore Escape Sequence` **off**, `Ignore DCS/CTCSS` on the data path, the FFSK transparent baud at 28800 on the wire, the **FFSK over-air rate at 2400 baud**, SDM enabled, and `Output SDMs Automatically` for the side channel [deviation tuning](04-tune-your-link.md) and station hail use. |
   | **pdn-internal** | For a board on the radio's internal options connector. Everything in pdn-extra, with CCDI (28800 baud), audio (R2/T12) and PTT (IOP_GPIO1 as External PTT 1 input) all on that connector. AUX_GPI1 is released, so only the board can key the radio. |

   No profile touches frequencies, channels or power, so you can lay one onto
   a radio that is already right for its site. They **do** rewire the
   radio's audio and PTT: pdn-basic and pdn-extra move the modem to the auxiliary connector's R2/T12
   taps (from the older R1/T13 taps), set AUX_GPI1 as External PTT 1 input and
   External PTT 1 to transmit Data from Audio Tap In, program F1 to Squelch
   Override and set the Tx timer to 250 s. R2/T12 changes the receive level and the
   transmit level the radio needs, so re-check the audio level after programming a
   radio that was on the old taps.

   Two more things worth knowing before you apply one to a working radio:
   **pdn-basic forces the command baud to 28800 and the power-up state to command
   mode**, so a radio deliberately set to something else (or a PDN port whose
   config says a different baud) will stop matching. And **pdn-extra's SDM switch
   drags the radio's SDM auto-acknowledgements on with it**, which is a transmit
   behaviour, and fixes the over-air FFSK rate at 2400 baud - both ends of a
   TNC-less link have to agree on that.

6. Press **Program radio** and confirm.
7. If the panel says **"Power-cycle the radio now"**, switch the radio off and
   on again. It waits about 90 seconds for you.
8. Watch it read the codeplug, write it back, and bring the port up again. The
   whole thing takes two or three minutes. The radio restarts on the new codeplug by
   itself when the write commits; there is no second power-cycle to do.

If you picked **pdn-extra** you have just set all five of the
[TNC-less link gotchas](06-tnc-less-tait-links.md#the-setup-gotchas-program-the-radio-right)
in one go - the ones people otherwise get wrong one at a time in the CPS.

## What it changes

Exactly this, and nothing else:

- **Channel 1 becomes the channel you typed**: frequency, bandwidth and power.
- **The channel list becomes just that one channel**, unless you unticked *Delete
  them, leaving only this one*. Whatever else was programmed in there - channel 2,
  the old network's channel 7 - is gone. A PDN port drives one frequency, and a
  leftover channel is only ever a way to end up transmitting somewhere you did not
  intend. Untick it and only channel 1 is touched: a narrower write, which is also
  the one to fall back on if a full replacement is refused by the radio.
- **Any CTCSS or DCS on that channel is cleared.** A packet channel is
  carrier-squelch. An inherited receive tone would silently mute every frame from a
  peer that does not send it, with no error anywhere - a horrible fault to chase.
- **The profile you chose**, if any, applied to the radio's data record and its
  profile blocks: the audio tap block (0x3B), PTT table (0x19), digital I/O line
  table (0x37), front-panel key and function tables (0x0F, 0x03, 0x18) and the
  network Tx timer (0x15).

Apart from that profile's writes, everything else in the codeplug - the radio's
identity, its GPS and customer-data blocks, its squelch tightness, any other audio,
PTT or I/O settings - is read, kept and written back untouched.

## Safety net

- **The current codeplug is saved first.** Before a byte is written, the codeplug
  as read off the radio is snapshotted to a `.m8p` file on the node, under
  `/var/lib/packetnet/codeplug-backups/`. The panel tells you the filename. That
  file opens in the Tait CPS, and `tait-codeplug` can write it back.
- **The port always comes back.** It is stopped for the duration - it has to be,
  because the node has to let go of the radio's serial port - and it is brought
  back into service whether the run succeeded, failed or was cancelled. The run
  waits for the radio to finish restarting before it hands the port back, so the
  port picks its radio control up again rather than coming back without it. If the
  radio has not answered within 45 seconds the port comes back anyway and the panel
  says so; get the radio talking and restart the port to attach it.
- **Nothing keys the radio.** All of this happens over the programming lead. The one
  exception is a radio set to start in *transparent* mode on its microphone socket:
  it sends whatever arrives there, including the programmer's first character. Put
  such a radio on a dummy load.
- **The wrong radio is refused.** The serial number read from the radio must match the
  port's Radio control, and must not be another port's. Otherwise nothing is written.
- **The frequency is checked against the radio.** The radio's band split is read
  off the product code in the codeplug, and a frequency outside it (144 MHz typed
  into a 70 cm radio) is refused before the write, not discovered afterwards.
- **Stop** abandons a run - up until the write block opens. Past that point the
  codeplug is being modified and stopping half way would leave it partly applied,
  so a started write always runs to its commit.

## When the panel isn't there

The section only appears for a radio it can actually program:

| Situation | Why not | What to do instead |
|---|---|---|
| The port has a `rig:` CAT radio, or its modem is not on this machine | There is no Tait here to program | - |
| You have not saved the port yet | The run acts on the live node, not on your unsaved draft | Save the port, then re-open the editor |
| The radio lives on a [head-end](08-split-station-head-end.md) | Programming latches the radio as it boots, over a directly-cabled serial line - and you have to be at the radio to power-cycle it anyway | Run the `tait-codeplug` CLI on the head-end box |

## If it goes wrong

The panel says what the run was doing when it failed - *"Failed while writing the
codeplug: …"* - and keeps the whole run log under **Run log**, so you can see how
far it got. The node's own log has the full fault including the stack trace:

```sh
journalctl -u packetnet -n 200 | grep -i codeplug
```

| What you see | What it means |
|---|---|
| *"the radio never entered programming mode"* | The power-cycle didn't land in the window, the cable is on the wrong port, or the radio isn't powered. Try again and switch the radio off and on while the prompt is on screen. |
| *"the radio stopped answering while writing the codeplug"* | It **did** enter programming mode and then went quiet, so this is not a missed power-cycle: suspect the lead, or the radio refusing a command. If it happens with *Delete them, leaving only this one* ticked, try it unticked - that writes the channel table at the shape the radio already has. |
| *"refusing to write: the radio's database version … is not validated"* | The field offsets are database-version-specific and this radio's is outside the validated set. Nothing was written. |
| *"the radio is a B1 band split … which does not cover …"* | The frequency you typed is outside what that radio's hardware can reach. Nothing was written. |
| *"port … is busy with a tuning session"* | Stop the [tuning session](04-tune-your-link.md) first. |

In every one of those the port is back in service and the radio is untouched -
each of them is caught before the write block opens. A failure *during* the write
(a cable pulled, the radio switched off mid-transfer) is the one case where the
codeplug may be partly applied: re-run it, or restore the backup with the CLI.

## Check the antenna: Test transmit

Under **Advanced**, a port with Radio control on a Tait has a **Test transmit** button. It keys the radio
for about a second with nothing modulating it, reads the forward and reverse power
detectors on its directional coupler while it is up, and tells you what they said.
It is the "is the antenna actually connected" check, without a test set.

> [!WARNING]
> This **transmits** a carrier on the radio's current channel. Have an antenna or a
> dummy load on it. Keying into an open socket is exactly what the test is for, but
> it is still a transmission into a mismatch.

It works on any attached Tait, including one on a [head-end](08-split-station-head-end.md),
and the port stays in service throughout - so the node may briefly key over the top
of it. It is **admin**-scoped and audited.

### What you get back

| Field | What it is |
|---|---|
| **Forward** | CCTM 318, the forward detector's DC millivolts, with the idle offset subtracted |
| **Reverse** | CCTM 319, the same for the reverse detector |
| **VSWR (est.)** | An **estimate** derived from those two. See below. |
| **Verdict** | Looks fine / Slightly high / High reverse power / PA folded back / Radio refused to transmit / Nothing came out |

### Why the VSWR is an estimate and not a measurement

Because Tait never published what would make it a measurement. CCTM 318 and 319
return raw detector-diode millivolts (Service Manual MMA-00005-05, Table 4.5); there
is no millivolts-to-watts curve anywhere in the documentation, and Tait's own service
tooling never computes VSWR from them - the reverse detector is there to drive
mismatch *protection*, not measurement.

What can be said is that detector voltage goes as the square root of power (the
calibration database stores "Power Level Sqrt" constants), so the offset-corrected
reverse/forward **voltage** ratio is an estimate of the reflection coefficient
directly, and (1+r)/(1-r) an estimate of VSWR. That holds only if the two detectors
share a transfer constant and the coupler's directivity floor is well below the
reflected signal, neither of which is specified. So: **treat the number as an
indication, and a change in it between runs on one station as the real signal.**
Below 200 mV of corrected forward power the panel refuses to give a figure at all,
because down there the reverse reading is diode knee and directivity floor rather
than reflected power.

The service manual does tabulate go/no-go figures per band split at High power into
a good load (Tables 11.3 and 12.3), and the panel quotes them when it knows the
band. They are High-power-only and they span both the 25 W and the larger bodies,
which the product code does not tell apart, so they are context rather than a test.

### The two failures worth knowing about

**"PA folded back"** is the strongest signal here, and it comes straight out of the
manual's own fault-finding: a momentarily very high reverse power means the antenna
VSWR threshold has been exceeded and the PA has shut back to very low power (Task 4,
p.280). From the node that looks like the forward reading falling off a cliff
part-way through the key, which is what the panel watches for. On the radio itself
this is the **two-warble High Reverse Power warning** - if you have heard your radio
warble at you on PTT, this is what it was saying.

There is no CCDI message for that warning: the radio beeps at whoever is standing
next to it and tells software nothing, which is why the node has to infer it from
the detectors. The one exception is a radio whose codeplug has *Override VSWR
Foldback Power* set - that one refuses to transmit outright, and the refusal *does*
reach software as a Tx Inhibited progress message. The panel reports that as **"Radio
refused to transmit"**, and lists the manual's other causes for it (over-temperature,
synthesiser out of lock, channel power set to Off, Tx Inhibit on channel activity, a
Tx lockout timer), because the radio does not say which one fired.

## The same thing from a terminal

The panel is a front-end to
[`tait-codeplug`](https://github.com/M0LTE/tait-codeplug), which does more than the
panel exposes - every field of the CPS Data form, multi-channel tables, an
interactive editor, and reading a codeplug to a file. It is a single self-contained
binary; see [7. Advanced tooling](07-advanced-tooling.md).

```sh
tait-codeplug patch /dev/ttyUSB0 ch0.rxfreq 144.812500
tait-codeplug patch /dev/ttyUSB0 profile pdn-extra
tait-codeplug read  /dev/ttyUSB0 > radio-backup.m8p
```

A split channel - a duplex link, or working through a repeater - is a CLI job:
the panel is deliberately simplex-only, because packet is.

## Next

The radio is programmed - now [see your link quality →](02-see-your-link-quality.md),
or if you gave it **pdn-extra** and have a second one,
[run a link with no TNC at all →](06-tnc-less-tait-links.md).
