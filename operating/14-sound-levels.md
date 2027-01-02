# 14. Set your sound levels

For a port whose modem is a sound card (a CM108 interface, an AIOC, a USB codec). Open it with **Levels** on the port's card in the panel. It is the one place levels are set, for every port and service that uses a sound card.

pdn owns the card's mixer. A level you set is saved for that physical card, put on it before the port opens, and put back within about 10 seconds if something else moves it, so there is no need for `alsamixer` or `alsactl`. Automatic gain, microphone boost, input monitoring and effects are switched off at the same time and kept off; the **Kept off** list shows what the card has and whether it really is off. Until you set a level, pdn leaves the card exactly as it was found.

A card with no serial number of its own, as most CM108 types are, is known by the USB socket it is in. In another socket it counts as a new card, so set its levels again.

Changing levels and sending the tone need the admin scope.

## Receive

1. Open the radio's squelch fully, and leave it open. If the radio has more than one audio output, use the one that does not follow the volume knob.
2. Start the port and wait for a clear channel.
3. Bring the noise into the green zone, -24 dBFS give or take 3, with the slider or the 1 dB buttons. **Set it for me** moves it in one go.

The meter tells you which way to go, and says so if the noise is missing, clipping or not steady. If the card runs out of range, change the radio's audio output level. The card's own steps set how finely the level moves; the figure shown is what the card reads back.

On SSB there is no such target: set the level so that strong signals peak at about -18 to -9 dBFS.

Turning the level down by more than about 6 dB can make an FM port think the channel is busy for up to 20 seconds, until it has learned the new noise level.

## Transmit

On FM the transmit level sets the deviation. It is measured by the carrier null method: a steady tone makes an FM carrier vanish when the deviation is 2.405 times the tone's frequency, so pdn sends the tone whose null is at the deviation you want. You need an SDR on another computer that can hear the radio.

1. Put the radio on a dummy load or a clear channel, at low power.
2. Choose the peak deviation: 2.5 kHz for 12.5 kHz channels, 5 kHz for 25 kHz channels.
3. Tune the SDR to the transmit frequency, zoom in to about ±5 kHz, and use its finest resolution.
4. Turn the level down by 10 dB or more and send the tone. The SDR shows a carrier with a line either side, one tone away.
5. Raise the level until the **first** time the centre line disappears: 1 dB at a time, then 0.1 dB for the deepest null. Later nulls are at much greater deviation.
6. Press **Stop**.

The tone waits up to 30 seconds for a clear channel and lasts up to 60. Your callsign goes out in Morse in front of it, unless it has in the last 15 minutes. A port that listens by ear waits until it has heard nothing for half a second. The level can be changed while it is being sent, and the port's own transmissions then use the same level.

The radio's transmit audio path must be flat. If it is pre-emphasised (a microphone input usually is), the deviation is right only at the tone's frequency.

The level is made of the card's own control, which moves in steps, and a software part that makes up the difference and only ever turns down.
