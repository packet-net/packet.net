This is a fix release. A dial to a peer a second or two after the previous link to it has closed now goes through, waiting for the old link's disconnect instead of being refused as already connected. The other change is test-only; no settings change.

### Fixed

- **Dialling a peer straight after the link closed.** The owner's close waits for the peer to acknowledge the last data and for the disconnect to go. A dial made in that window could see the link as still up and fail with "Already connected to ... from ...". It now waits for the old link's disconnect and then connects. No setting is involved (#999, #1000).

### Test-only

- #1003 fixes two races in the `ofdm-fm` port transport tests: the fake clock could run ahead of the DSP, and a fixed settle guessed when a stack had nothing in hand. No product behaviour changes, and no library, modem or configuration change.
