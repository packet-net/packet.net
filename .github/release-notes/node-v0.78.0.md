**Breaking**

- The eight fixed OFDM-FM sound-modem modes are removed: `ofdm-fm-narrow`, `ofdm-fm-6k`, `ofdm-fm-6k-fast`, `ofdm-fm-8k`, `ofdm-fm-8k-r56`, `ofdm-fm-8k-r78`, `ofdm-fm-8k-follow` and `ofdm-fm-8k-adaptive`. A `soundmodem` port still naming one stays down with `mode "..." was removed; use an ofdm-fm port`, the rest of the node starts, and no other config change is accepted until it is fixed. Change the port to `kind: ofdm-fm` (the adaptive modem, unaffected by this release) or to another mode. Both ends of a link need the same change.
- With two or more ports on removed modes, fix them all in one save, in the raw config editor: each save validates the whole config.

**Fixed**

- A sound card fault no longer ends the node or leaves the radio keyed. The port is faulted and retried, and the other ports carry on. ARDOP and paging reopen themselves.
- A key-up time limit now forces the PTT off. There is no setting: it is worked out from the port's mode, and is 35 s on an `ofdm-fm` port.
- The PTT is opened before the sound card, so a key left latched by a crash is cleared even if the card will not open. PTT failures are logged.

**Changed**

- pdn-soundmodem 0.121.0 -> 0.124.0.
