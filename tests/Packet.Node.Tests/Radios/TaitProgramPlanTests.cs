using M0LTE.Tait.Codeplug;
using Packet.Node.Core.Radios.Programming;

namespace Packet.Node.Tests.Radios;

/// <summary>
/// The pure half of codeplug programming (#779): turning what the operator typed into a plan, and
/// applying that plan to a codeplug. Both run before the radio is touched, so a bad form field is a
/// 400 rather than a port that has been taken off the air for nothing.
/// </summary>
/// <remarks>
/// The codeplug images here are built the way <c>M0LTE.Tait.Codeplug</c>'s own tests build them -
/// the item index (0x01), a channel table (0x05), a CIB index (0x07), the data/signalling record
/// (0x09), and the blocks the PDN profiles write (0x03, 0x0F, 0x15, 0x19, 0x37, 0x3B) at the sizes
/// a real radio carries - so the assertions are about <em>our</em> plan and reader logic. What the
/// individual field writes put on the wire is the library's business, and is hardware-validated
/// there.
/// </remarks>
[Trait("Category", "Node")]
public sealed class TaitProgramPlanTests
{
    private const long TwoMetres = 144_812_500;

    [Fact]
    public void A_complete_request_parses()
    {
        var request = new TaitProgramRequest(TwoMetres, null, "narrow", "high", "pdn-extra");

        TaitProgramPlan.TryParse(request, out var plan, out string error).Should().BeTrue(error);

        plan.RxFrequencyHz.Should().Be(TwoMetres);
        plan.TxFrequencyHz.Should().Be(TwoMetres, "an omitted TX frequency means simplex");
        plan.Bandwidth.Should().Be(Bandwidth.Narrow);
        plan.Power.Should().Be(PowerLevel.High);
        plan.Profile.Should().Be(TaitPdnProfile.Extra);
        plan.ToWire().Should().Be(new TaitProgramPlanInfo(TwoMetres, TwoMetres, "narrow", "high", "pdn-extra", true));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("")]
    [InlineData(null)]
    public void An_absent_profile_means_none(string? profile)
    {
        var request = new TaitProgramRequest(TwoMetres, null, "wide", "low", profile);

        TaitProgramPlan.TryParse(request, out var plan, out _).Should().BeTrue();

        plan.Profile.Should().Be(TaitPdnProfile.None);
    }

    [Fact]
    public void A_split_channel_keeps_both_frequencies()
    {
        var request = new TaitProgramRequest(145_625_000, 145_025_000, "narrow", "medium", "none");

        TaitProgramPlan.TryParse(request, out var plan, out _).Should().BeTrue();

        plan.RxFrequencyHz.Should().Be(145_625_000);
        plan.TxFrequencyHz.Should().Be(145_025_000);
    }

    [Theory]
    // No frequency at all, and frequencies no Tait band split reaches.
    [InlineData(null, "rxFrequencyHz")]
    [InlineData(14_100_000L, "rxFrequencyHz")]
    [InlineData(2_400_000_000L, "rxFrequencyHz")]
    public void An_implausible_rx_frequency_is_refused(long? hz, string expected)
    {
        var request = new TaitProgramRequest(hz, null, "narrow", "high", "none");

        TaitProgramPlan.TryParse(request, out _, out string error).Should().BeFalse();

        error.Should().Contain(expected);
    }

    [Theory]
    [InlineData("12.5", "bandwidth")]
    [InlineData(null, "bandwidth")]
    public void An_unknown_bandwidth_is_refused(string? bandwidth, string expected)
    {
        var request = new TaitProgramRequest(TwoMetres, null, bandwidth, "high", "none");

        TaitProgramPlan.TryParse(request, out _, out string error).Should().BeFalse();

        error.Should().Contain(expected);
    }

    [Fact]
    public void Power_off_is_refused_even_though_the_codeplug_has_it()
    {
        // A channel the radio cannot transmit on is never what this panel is being asked for, so
        // `off` is deliberately not one of the accepted spellings.
        var request = new TaitProgramRequest(TwoMetres, null, "narrow", "off", "none");

        TaitProgramPlan.TryParse(request, out _, out string error).Should().BeFalse();

        error.Should().Contain("power must be one of");
    }

    [Fact]
    public void An_unknown_profile_is_refused()
    {
        var request = new TaitProgramRequest(TwoMetres, null, "narrow", "high", "pdn-everything");

        TaitProgramPlan.TryParse(request, out _, out string error).Should().BeFalse();

        error.Should().Contain("pdn-basic");
    }

    [Fact]
    public void A_null_request_is_refused_rather_than_thrown()
    {
        TaitProgramPlan.TryParse(null, out _, out string error).Should().BeFalse();

        error.Should().Contain("required");
    }

    [Fact]
    public void A_frequency_outside_the_radios_own_band_split_is_refused()
    {
        // TMAB12-B100_0201 is a B1 split: 136-174 MHz. 70 cm does not fit, and this is the mistake
        // actually worth catching - the operator has the wrong radio in front of them.
        var plan = Plan(433_400_000);

        plan.CheckBand("TMAB12-B100_0201").Should().Contain("B1").And.Contain("433.4 MHz");
    }

    [Fact]
    public void A_frequency_inside_the_radios_band_split_is_allowed()
    {
        Plan(TwoMetres).CheckBand("TMAB12-B100_0201").Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("something-that-is-not-a-tait-product-code")]
    public void An_unreadable_product_code_does_not_block_the_write(string? productCode)
    {
        // The write path has its own database-version guard. Refusing to program a radio whose model
        // string we could not parse would be a worse failure than trusting a deliberate operator.
        Plan(433_400_000).CheckBand(productCode).Should().BeNull();
    }

    [Fact]
    public void Applying_a_plan_leaves_exactly_one_channel()
    {
        var fields = Codeplug(channels: 6);

        Plan(TwoMetres).ApplyTo(fields);

        fields.ChannelCount.Should().Be(1);
        fields.GetRxFrequencyHz(0).Should().Be(TwoMetres);
        fields.GetTxFrequencyHz(0).Should().Be(TwoMetres, "a simplex channel transmits where it receives");
        fields.GetBandwidth(0).Should().Be(Bandwidth.Narrow);
        fields.GetPowerLevel(0).Should().Be(PowerLevel.High);
    }

    [Fact]
    public void A_split_plan_writes_the_separate_rx_and_tx_frequencies()
    {
        var fields = Codeplug();

        Plan(145_625_000, tx: 145_025_000).ApplyTo(fields);

        fields.GetRxFrequencyHz(0).Should().Be(145_625_000);
        fields.GetTxFrequencyHz(0).Should().Be(145_025_000);
    }

    [Fact]
    public void The_written_channel_is_carrier_squelch()
    {
        // Whatever the radio used to do, the channel this panel writes is a packet channel: a
        // leftover RX tone would mute every frame from a peer that does not send it, with no error
        // anywhere. Deliberate, documented, and asserted here so it cannot quietly stop happening.
        var fields = Codeplug();
        fields.SetRxSubaudibleType(0, SubaudibleType.Ctcss);
        fields.SetTxSubaudibleType(0, SubaudibleType.Ctcss);

        Plan(TwoMetres).ApplyTo(fields);

        fields.GetRxSubaudibleType(0).Should().Be(SubaudibleType.None);
        fields.GetTxSubaudibleType(0).Should().Be(SubaudibleType.None);
    }

    [Fact]
    public void The_basic_profile_turns_the_ccdi_command_channel_on()
    {
        var fields = Codeplug();

        Plan(TwoMetres, profile: "pdn-basic").ApplyTo(fields);

        fields.CcdiModeAllowed.Should().BeTrue();
        fields.PowerupState.Should().Be(DataPowerupMode.CommandMode);
        fields.CcdiProgressMessageEnabled.Should().BeTrue();
        fields.CommandModeBaud.Should().Be(FfskBaud.Baud28800);
        fields.DataPort.Should().Be(DataPort.Mic);
        fields.TransparentModeEnabled.Should().BeFalse("pdn-basic stops short of the internal modem");

        // 0.16.0's profiles also program the aux-connector packet wiring, F1 and the Tx timer.
        fields.GetRxTapOutNode().Should().Be(2, "the aux-connector wiring uses R2");
        fields.GetEptt1TapInNode().Should().Be(12, "the aux-connector wiring uses T12");
        fields.GetDigitalIoRole(DigitalIoLine.AuxGpi1).Should().Be(DigitalIoRole.ExternalPtt1Input);
        fields.GetPttTransmission(PttSource.ExternalPtt1).Should().Be(PttTransmission.DataFromAudioTapIn);
        fields.GetFunctionKeyRole(FunctionKey.F1).Should().Be(FunctionKeyRole.SquelchOverride);
        fields.TxTimerSeconds.Should().Be(CodeplugFields.MaxTxTimerSeconds);
    }

    [Fact]
    public void The_extra_profile_adds_the_internal_modem_and_the_sdm_side_channel()
    {
        var fields = Codeplug();

        Plan(TwoMetres, profile: "pdn-extra").ApplyTo(fields);

        fields.CcdiModeAllowed.Should().BeTrue("pdn-extra includes pdn-basic");
        fields.TransparentModeEnabled.Should().BeTrue();
        fields.IgnoreEscapeSequence.Should().BeFalse("without this the radio cannot escape back to command mode");
        fields.SdmEnabled.Should().BeTrue();
        fields.CcdiSdmOutputEnabled.Should().BeTrue();
    }

    [Fact]
    public void The_internal_profile_moves_ccdi_audio_and_ptt_to_the_internal_connector()
    {
        var codeplug = Codeplug(channels: 3);
        Plan(146_500_000, profile: "pdn-internal").ApplyTo(codeplug);

        TaitRadioSettings read = TaitCodeplugReader.Describe(codeplug.Image);

        read.Profile.Should().Be("pdn-internal");
        read.Data.Should().Be(new TaitRadioConnections(true, 28800, "internal", "R2", "T12", "internal", 250));
        read.Channels.Should().Equal(
            new TaitRadioChannel(146_500_000, 146_500_000, "narrow", "high", read.RxTone!, read.TxTone!));
    }

    [Fact]
    public void Profile_none_leaves_the_data_record_alone()
    {
        var fields = Codeplug();
        byte[] before = [.. fields.Image.Require(0x09, 0).Data];

        Plan(TwoMetres).ApplyTo(fields);

        fields.Image.Require(0x09, 0).Data.Should().Equal(before);
    }

    [Fact]
    public void The_reader_reports_simplex_and_split_tx_frequencies()
    {
        var simplex = Codeplug();
        simplex.SetRxFrequencyHz(0, TwoMetres);
        simplex.SetTxFrequencyHz(0, TwoMetres);

        TaitRadioSettings fromSimplex = TaitCodeplugReader.Describe(simplex.Image);
        fromSimplex.RxFrequencyHz.Should().Be(TwoMetres);
        fromSimplex.TxFrequencyHz.Should().Be(TwoMetres);

        var split = Codeplug();
        split.SetRxFrequencyHz(0, 145_625_000);
        split.SetTxFrequencyHz(0, 145_025_000);

        TaitRadioSettings fromSplit = TaitCodeplugReader.Describe(split.Image);
        fromSplit.RxFrequencyHz.Should().Be(145_625_000);
        fromSplit.TxFrequencyHz.Should().Be(145_025_000);
    }

    [Fact]
    public void Profile_detection_follows_the_data_block_not_the_other_profile_records()
    {
        TaitCodeplugReader.Describe(Codeplug().Image).Profile.Should().Be("none");

        var basic = Codeplug();
        Plan(TwoMetres, profile: "pdn-basic").ApplyTo(basic);
        TaitCodeplugReader.Describe(basic.Image).Profile.Should().Be("pdn-basic");

        // Customised wiring and other profile side effects outside the data block.
        basic.SetRxTapOutNode(1);
        basic.SetDigitalIoRole(DigitalIoLine.AuxGpi1, DigitalIoRole.Unassigned);
        basic.SetPttTransmission(PttSource.ExternalPtt1, PttTransmission.Voice);
        basic.SetFunctionKeyRole(FunctionKey.F1, FunctionKeyRole.Unassigned);
        basic.TxTimerSeconds = 60;
        TaitCodeplugReader.Describe(basic.Image).Profile.Should().Be("pdn-basic");

        var extra = Codeplug();
        Plan(TwoMetres, profile: "pdn-extra").ApplyTo(extra);
        TaitCodeplugReader.Describe(extra.Image).Profile.Should().Be("pdn-extra");
        extra.SetRxTapOutNode(1);
        extra.SetDigitalIoRole(DigitalIoLine.AuxGpi1, DigitalIoRole.Unassigned);
        extra.SetPttTransmission(PttSource.ExternalPtt1, PttTransmission.Voice);
        extra.SetFunctionKeyRole(FunctionKey.F1, FunctionKeyRole.Unassigned);
        extra.TxTimerSeconds = 60;
        TaitCodeplugReader.Describe(extra.Image).Profile.Should().Be("pdn-extra");
    }

    [Fact]
    public void Profile_detection_survives_a_data_only_codeplug_and_split_data_record()
    {
        var full = Codeplug();
        Plan(TwoMetres, profile: "pdn-basic").ApplyTo(full);
        byte[] data = full.Image.SectionBytes(0x09);

        // Data block only: no side-effect blocks or item-index entries at all.
        var dataOnly = new CodeplugImage(
            [new KeyValuePair<string, string>("DBVer", "0095")],
            [
                new CodeplugRecord(0x01, 0, Convert.FromHexString("05B50001000800070F0001000200")),
                new CodeplugRecord(0x05, 0, new byte[23]),
                new CodeplugRecord(0x07, 0, new byte[2]),
                new CodeplugRecord(0x09, 0, data),
            ]);
        TaitCodeplugReader.Describe(dataOnly).Profile.Should().Be("pdn-basic");

        // The same block split into the 32 + 5 records a real .m8p carries.
        var split = new CodeplugImage(
            [new KeyValuePair<string, string>("DBVer", "0095")],
            [
                new CodeplugRecord(0x01, 0, Convert.FromHexString("05B50001000800070F0001000200")),
                new CodeplugRecord(0x05, 0, new byte[23]),
                new CodeplugRecord(0x07, 0, new byte[2]),
                new CodeplugRecord(0x09, 0, data[..32]),
                new CodeplugRecord(0x09, 1, data[32..]),
            ]);
        TaitRadioSettings settings = TaitCodeplugReader.Describe(split);
        settings.Profile.Should().Be("pdn-basic");
        settings.ChannelCount.Should().Be(1);
        settings.DatabaseVersion.Should().Be("0095");
    }

    [Fact]
    public void A_short_data_record_does_not_hide_the_other_readable_fields()
    {
        var shortData = new CodeplugImage(
            [new KeyValuePair<string, string>("DBVer", "0095")],
            [
                new CodeplugRecord(0x01, 0, Convert.FromHexString("05B50001000800070F0001000200")),
                new CodeplugRecord(0x05, 0, new byte[23]),
                new CodeplugRecord(0x07, 0, new byte[2]),
                new CodeplugRecord(0x09, 0, new byte[20]),
            ]);

        TaitRadioSettings settings = TaitCodeplugReader.Describe(shortData);

        settings.Profile.Should().Be("none");
        settings.ChannelCount.Should().Be(1);
        settings.DatabaseVersion.Should().Be("0095");
    }

    private static TaitProgramPlan Plan(long rx, long? tx = null, string profile = "none")
    {
        TaitProgramPlan.TryParse(
            new TaitProgramRequest(rx, tx, "narrow", "high", profile), out var plan, out string error)
            .Should().BeTrue(error);
        return plan;
    }

    // The item index (record 0x01) entries for the items a plan or a profile touches: the channel
    // table (0x05, 181 bits x 1), its CIB index (0x07, 15 bits x 1) and the blocks the PDN profiles
    // write - function table (0x03), key table (0x0F), network table (0x15), programmed-key list
    // (0x18), audio block (0x3B) and digital line table (0x37), as a real readout carries them.
    private const string ItemIndex =
        "05B50001000800" + "070F0001000200" + "030E0041000200" + "0F140004000100" +
        "15140101001200" + "18160000000300" + "3B5F0004000900" + "3784000F000600";

    // A factory-default TM8110 digital I/O line table (record 0x37, 15 lines, every line unassigned).
    private const string DefaultDigitalIoTable =
        "960134E9FCC664A8000000000000C055004D3ABF3554000000000000002B80269D5F1A2A00000000000090194093CE6F0C860A0000000000006805D0A4F32B4305000000000000B60268D2F9CDA1020000000000005C0134E9FCC65001000000000080AE009A747E73A80000000000008067004D3ABF31182A000000000000F0194093CE6F2C860A0000000000008006D0A4F31B93A102000000000000A10134E9FCC666A80000000000008068004D3ABF311A2A000000000000301A4093CE6FAC860A0000000000009006C32FB21824A202000000000000";

    /// <summary>A minimal codeplug of the shape a real radio carries: the item index (0x01), the
    /// 181-bit-per-channel table (0x05), the CIB channel index (0x07), the data/signalling record
    /// (0x09) and the blocks the PDN profiles write, at their real sizes.</summary>
    private static CodeplugFields Codeplug(int channels = 1)
    {
        var image = new CodeplugImage(
            [new KeyValuePair<string, string>("DBVer", "0095")],
            [
                new CodeplugRecord(0x01, 0, Convert.FromHexString(ItemIndex)),
                new CodeplugRecord(0x03, 0, new byte[114]),
                new CodeplugRecord(0x05, 0, new byte[23]),
                new CodeplugRecord(0x07, 0, new byte[2]),
                new CodeplugRecord(0x09, 0, new byte[37]),
                new CodeplugRecord(0x0F, 0, new byte[10]),
                new CodeplugRecord(0x15, 0, new byte[25]),
                new CodeplugRecord(0x19, 0, new byte[12]),
                new CodeplugRecord(0x37, 0, Convert.FromHexString(DefaultDigitalIoTable)),
                new CodeplugRecord(0x3B, 0, new byte[20]),
            ]);
        var fields = CodeplugFields.Open(image);
        while (fields.ChannelCount < channels)
        {
            fields.AddChannel();
        }

        return fields;
    }
}
