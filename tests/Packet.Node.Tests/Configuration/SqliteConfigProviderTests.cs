using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Packet.Node.Core.Configuration;
using Packet.Node.Tests.Support;

namespace Packet.Node.Tests.Configuration;

/// <summary>
/// Behavioural tests for <see cref="SqliteConfigProvider"/> - the config-in-DB provider
/// (#473). Covers the NON-NEGOTIABLE first-boot YAML→DB migration (an existing install's
/// hand-tuned /etc YAML is imported unchanged, runs identically, and a second boot reads
/// the DB not the YAML), idempotency, the seed fallbacks, and the write path (TryApply
/// persists + raises OnChange once; persist-before-advance: a DB write failure does NOT
/// advance Current).
///
/// Boot-fails-on-broken-config applies to the IMPORT paths only (a present-but-invalid legacy
/// YAML or seed, which the operator is asking the node to adopt right now). An ALREADY-PERSISTED
/// config that no longer validates is logged loudly and booted anyway, because the provider is
/// constructed before the web host and a throw there is a restart loop with no way in to fix it
/// (#727 item 5).
/// </summary>
public sealed class SqliteConfigProviderTests : IDisposable
{
    private readonly string dir;
    private readonly string dbPath;
    private readonly string yamlPath;

    public SqliteConfigProviderTests()
    {
        dir = TestPaths.NewPath("pdn-cfgprovider");
        Directory.CreateDirectory(dir);
        dbPath = Path.Combine(dir, "pdn.db");
        yamlPath = Path.Combine(dir, "packetnet.yaml");
    }

    private const string LabYaml = """
        schemaVersion: 1
        identity:
          callsign: M0LTE-7
          alias: LONDON
          grid: IO91wm
        ports:
          - id: vhf
            enabled: true
            transport:
              kind: kiss-tcp
              host: 127.0.0.1
              port: 8001
        management:
          auth:
            enabled: false
          telnet:
            enabled: true
            bind: 127.0.0.1
            port: 8011
          http:
            bind: 0.0.0.0
            port: 8080
        tailscale:
          enabled: true
          hostname: rdg-pdn
          tags:
            - tag:server
        """;

    // A config that validated on node-v0.40 and does not on 0.41.0: two soundmodem ports on
    // one ALSA device, distinguished only by mode (#711 C074 narrowed the endpoint key).
    private const string TwoModemsOneDeviceYaml = """
        schemaVersion: 1
        identity:
          callsign: M0LTE-7
          alias: LONDON
        ports:
          - id: hf-bpsk
            enabled: true
            transport:
              kind: soundmodem
              device: default
              mode: bpsk1200
          - id: hf-afsk
            enabled: true
            transport:
              kind: soundmodem
              device: default
              mode: afsk1200
        management:
          auth:
            enabled: false
          telnet:
            enabled: false
        """;

    private SqliteConfigStore NewStore() => new(dbPath, new FakeTimeProvider());

    private SqliteConfigProvider NewProvider(
        string? configPath = null,
        string? seedPath = null,
        string? templatePath = null,
        CapturingLogger<SqliteConfigProvider>? logger = null,
        ISqliteConfigStore? store = null) =>
        new(store ?? NewStore(),
            configPath,
            seedPath,
            templatePath,
            markerDir: dir,
            new FakeTimeProvider(),
            logger);

    // --- The migration proof (NON-NEGOTIABLE) ---

    [Fact]
    public void First_boot_imports_the_legacy_YAML_into_the_DB_and_a_second_boot_reads_the_DB()
    {
        File.WriteAllText(yamlPath, LabYaml);
        var expected = NodeConfigYaml.Parse(LabYaml);
        var log = new CapturingLogger<SqliteConfigProvider>();

        // FIRST boot: row absent → import the YAML.
        using (var first = NewProvider(configPath: yamlPath, logger: log))
        {
            // (a) the loaded config EQUALS the YAML's, across the whole tree.
            first.Current.Identity.Should().Be(expected.Identity);
            first.Current.Ports.Should().Equal(expected.Ports);
            first.Current.Management.Should().Be(expected.Management);
            first.Current.Tailscale.Should().Be(expected.Tailscale);

            // (b) the migration is announced on the boot log - assert the RENDERED string,
            // not just the persisted value (a LoggerMessage arg-swap would still pass a
            // value-only assert but render garbage).
            log.Messages.Should().ContainSingle(m =>
                m.Level == LogLevel.Information
                && m.Text.Contains("Migrated config from")
                && m.Text.Contains(yamlPath)
                && m.Text.Contains("M0LTE-7"));

            // (c) the marker is written (auditability) but is NOT the idempotency authority.
            File.Exists(Path.Combine(dir, SqliteConfigProvider.MigrationMarkerName)).Should().BeTrue();
        }

        // (d) the DB now holds the imported config (byte-identical canonical JSON). The legacy YAML
        // is schemaVersion:1, so a fresh load brings it forward to the current schema via the v1→v2
        // migration (identity.alias is already "LONDON", so only the version stamp changes here).
        var inDb = NewStore().Load();
        inDb.Should().NotBeNull();
        NodeConfigJson.Serialize(inDb!.Value.Config).Should()
            .Be(NodeConfigJson.Serialize(expected with { SchemaVersion = NodeConfig.CurrentSchemaVersion }));

        // SECOND boot: row present → read the DB, NOT the YAML. Prove it by HAND-EDITING the
        // YAML on disk to a different callsign; the provider must ignore it (no hot file-watch,
        // and the row gates re-import).
        File.WriteAllText(yamlPath, LabYaml.Replace("M0LTE-7", "G0XXX-9"));
        var log2 = new CapturingLogger<SqliteConfigProvider>();
        using var second = NewProvider(configPath: yamlPath, logger: log2);

        second.Current.Identity.Callsign.Should().Be("M0LTE-7", "the second boot loads from the DB, not the edited YAML");
        log2.Messages.Should().NotContain(m => m.Text.Contains("Migrated config from"),
            "the import only runs when the row is absent — it must not re-run");
        log2.Messages.Should().Contain(m => m.Text.Contains("Loaded node config from pdn.db"));
    }

    [Fact]
    public void First_boot_imports_an_ofdm_fm_port_with_a_cabled_tait()
    {
        // #1103: the shape an ofdm-fm port needs for its radio's carrier. The first boot of a
        // node with this file used to stop with "a local radio (port/serial) is only valid on a
        // serial-modem transport".
        File.WriteAllText(yamlPath, """
            identity:
              callsign: M0LTE-1
            ports:
              - id: ofdm
                enabled: true
                transport:
                  kind: ofdm-fm
                  device: plughw:1,0
                  ptt: cm108:/dev/hidraw0
                radio:
                  kind: tait-ccdi
                  port: /dev/ttyUSB0
            """);

        using var provider = NewProvider(configPath: yamlPath);

        var port = provider.Current.Ports.Should().ContainSingle().Subject;
        port.Transport.Should().BeOfType<OfdmFmTransportConfig>();
        port.Radio!.Kind.Should().Be("tait-ccdi");
        port.Radio.Port.Should().Be("/dev/ttyUSB0");
    }

    [Fact]
    public void A_present_but_invalid_legacy_YAML_throws_at_boot()
    {
        // Blank callsign fails validation. The node must NOT silently template over an
        // operator's broken-but-fixable file - it boot-fails loudly.
        File.WriteAllText(yamlPath, "schemaVersion: 1\nidentity:\n  callsign: \"\"\n");

        var act = () => NewProvider(configPath: yamlPath);
        act.Should().Throw<InvalidOperationException>().WithMessage("*invalid*");
    }

    // --- Load-time validation of an ALREADY-PERSISTED config is non-fatal (#727 item 5) ---

    [Fact]
    public void An_invalid_blob_already_in_the_DB_is_logged_loudly_and_the_node_still_boots()
    {
        // It used to THROW here. This provider is constructed at the top of Program.cs, before
        // the web host exists, so that throw was an unhandled startup exception: the process
        // exited, systemd restarted it, it exited again, and the operator had no panel, no API
        // and no shipped recovery for the very config that needed editing.
        var store = NewStore();
        store.Save(new NodeConfig { Identity = new Identity { Callsign = "" } }).Should().BeTrue();
        var log = new CapturingLogger<SqliteConfigProvider>();

        using var provider = NewProvider(store: store, logger: log);

        provider.Current.Identity.Callsign.Should().BeEmpty("the node runs on the config it has");

        // Each error at Error level, naming the property, plus the one line telling the
        // operator what to do about it. Assert the RENDERED text, not just that something
        // was logged.
        log.Messages.Should().Contain(m =>
            m.Level == LogLevel.Error && m.Text.Contains("Stored config no longer validates"));
        log.Messages.Should().Contain(m =>
            m.Level == LogLevel.Error
            && m.Text.Contains("running on a config that no longer validates")
            && m.Text.Contains("pdn config import"));
    }

    [Fact]
    public void A_config_that_validated_before_711_still_boots_and_keeps_both_ports()
    {
        // The real upgrade case. #711 (C074) narrowed the soundmodem duplicate-endpoint key from
        // device/mode to device, so two soundmodem ports on one ALSA device in different modes
        // validated on node-v0.40 and stopped validating on 0.41.0. Every node configured that
        // way would have restart-looped on upgrade.
        var store = NewStore();
        store.Save(NodeConfigYaml.Parse(TwoModemsOneDeviceYaml)).Should().BeTrue();
        var log = new CapturingLogger<SqliteConfigProvider>();

        using var provider = NewProvider(store: store, logger: log);

        provider.Current.Ports.Select(p => p.Id).Should().Equal("hf-bpsk", "hf-afsk");

        // And the operator is told WHICH two ports collide, not merely that something is wrong -
        // the NodeConfigWarnings entry that names the duplicate.
        log.Messages.Should().Contain(m =>
            m.Text.Contains("'hf-bpsk'") && m.Text.Contains("'hf-afsk'") && m.Text.Contains("soundmodem:default"));
    }

    [Fact]
    public void A_write_is_still_validated_even_when_the_stored_config_is_not_valid()
    {
        // The whole bargain: boot on what is there, but never let it get worse. An invalid
        // candidate is rejected by TryApply exactly as before.
        var store = NewStore();
        store.Save(new NodeConfig { Identity = new Identity { Callsign = "" } }).Should().BeTrue();
        using var provider = NewProvider(store: store);

        provider.TryApply(provider.Current, out var errors).Should().BeFalse();
        errors.Should().NotBeEmpty();

        provider.TryApply(
            provider.Current with { Identity = new Identity { Callsign = "M0LTE-7" } }, out _)
            .Should().BeTrue("a repair through the panel must still land");
    }

    // --- Seed fallbacks ---

    [Fact]
    public void With_no_YAML_and_no_seed_it_seeds_the_in_code_template_and_boots_idle()
    {
        var log = new CapturingLogger<SqliteConfigProvider>();
        using var provider = NewProvider(configPath: yamlPath, logger: log);   // yamlPath does NOT exist

        provider.Current.Identity.Callsign.Should().Be(NodeConfigTemplate.PlaceholderCallsign);
        log.Messages.Should().Contain(m => m.Text.Contains("seeded the starter template"));
        NewStore().Load().Should().NotBeNull("the seeded template is persisted so a second boot reads the DB");
    }

    [Fact]
    public void The_config_path_YAML_wins_over_the_seed_and_template()
    {
        File.WriteAllText(yamlPath, LabYaml);
        var seed = Path.Combine(dir, "seed.yaml");
        File.WriteAllText(seed, LabYaml.Replace("M0LTE-7", "SEED-1"));

        using var provider = NewProvider(configPath: yamlPath, seedPath: seed);
        provider.Current.Identity.Callsign.Should().Be("M0LTE-7", "--config wins over the seed");
    }

    [Fact]
    public void The_seed_is_used_when_no_config_YAML_exists()
    {
        var seed = Path.Combine(dir, "seed.yaml");
        File.WriteAllText(seed, LabYaml.Replace("M0LTE-7", "SEED-1"));

        using var provider = NewProvider(configPath: yamlPath, seedPath: seed);   // yamlPath absent
        provider.Current.Identity.Callsign.Should().Be("SEED-1");
    }

    [Fact]
    public void A_present_but_invalid_seed_throws_rather_than_silently_templating()
    {
        var seed = Path.Combine(dir, "seed.yaml");
        File.WriteAllText(seed, "schemaVersion: 1\nidentity:\n  callsign: \"\"\n");

        var act = () => NewProvider(configPath: yamlPath, seedPath: seed);   // yamlPath absent
        act.Should().Throw<InvalidOperationException>().WithMessage("*invalid*");
    }

    // --- The write path ---

    [Fact]
    public void TryApply_a_valid_candidate_persists_advances_Current_and_raises_OnChange_once()
    {
        File.WriteAllText(yamlPath, LabYaml);
        using var provider = NewProvider(configPath: yamlPath);
        int onChange = 0;
        NodeConfig? observed = null;
        using var _ = provider.OnChange(c => { onChange++; observed = c; });

        var candidate = provider.Current with
        {
            Identity = provider.Current.Identity with { Grid = "JO01aa" },
        };
        provider.TryApply(candidate, out var errors).Should().BeTrue();
        errors.Should().BeEmpty();

        provider.Current.Identity.Grid.Should().Be("JO01aa");
        onChange.Should().Be(1);
        observed!.Identity.Grid.Should().Be("JO01aa");

        // Persisted: a fresh provider over the same DB reads the new value.
        using var reboot = NewProvider(configPath: yamlPath);
        reboot.Current.Identity.Grid.Should().Be("JO01aa");
    }

    // C069: the one write that could brick the node. A candidate stamped with a schema
    // version this build cannot read must be rejected like any other invalid candidate -
    // never persisted - because the loader's from > to migration throw escapes the
    // provider constructor and there is no shipped recovery for a bad row. And the row a
    // valid write leaves behind must always be readable by the build that wrote it: the
    // store stamps its OWN target version, not the caller's.
    [Fact]
    public void TryApply_a_future_schema_version_is_rejected_and_the_node_still_reboots()
    {
        File.WriteAllText(yamlPath, LabYaml);
        using (var provider = NewProvider(configPath: yamlPath))
        {
            var future = provider.Current with { SchemaVersion = NodeConfig.CurrentSchemaVersion + 1 };
            provider.TryApply(future, out var errors).Should().BeFalse();
            errors.Should().NotBeEmpty();
            errors.Should().Contain(e => e.Message.Contains("schemaVersion", StringComparison.Ordinal));

            // A legitimate edit that happens to carry a stale caller stamp still persists,
            // and persists AT CURRENT.
            var stale = provider.Current with
            {
                SchemaVersion = 1,
                Identity = provider.Current.Identity with { Grid = "JO01aa" },
            };
            provider.TryApply(stale, out var errs).Should().BeTrue();
            errs.Should().BeEmpty();
        }

        // The restart the bad stamp used to kill: the provider boots, reads the row, and
        // finds it stamped at the version this build targets.
        using var reboot = NewProvider(configPath: yamlPath);
        reboot.Current.Identity.Grid.Should().Be("JO01aa");
        NewStore().Load()!.Value.SchemaVer.Should().Be(NodeConfig.CurrentSchemaVersion,
            "the store stamps the version it targets, so a row is always readable by the build that wrote it");
    }

    [Fact]
    public void TryApply_an_invalid_candidate_is_rejected_atomically_no_event_no_persist()
    {
        File.WriteAllText(yamlPath, LabYaml);
        using var provider = NewProvider(configPath: yamlPath);
        var before = provider.Current;
        int onChange = 0;
        using var _ = provider.OnChange(_ => onChange++);

        var invalid = provider.Current with { Identity = provider.Current.Identity with { Callsign = "" } };
        provider.TryApply(invalid, out var errors).Should().BeFalse();

        errors.Should().NotBeEmpty();
        provider.Current.Should().BeSameAs(before);
        onChange.Should().Be(0);
    }

    [Fact]
    public void A_DB_write_failure_does_NOT_advance_Current_persist_before_advance()
    {
        // A store that boots fine (returns the seed on Load) but fails every Save — the
        // wedged-pdn.db case. TryApply must return false and leave Current untouched: the
        // node never runs on un-persisted config.
        File.WriteAllText(yamlPath, LabYaml);
        var failing = new SaveFailsStore();
        using var provider = NewProvider(store: failing, configPath: yamlPath);
        var before = provider.Current;
        int onChange = 0;
        using var _ = provider.OnChange(_ => onChange++);

        var candidate = provider.Current with { Identity = provider.Current.Identity with { Grid = "JO01aa" } };
        provider.TryApply(candidate, out var errors).Should().BeFalse();

        errors.Should().Contain(e => e.Path == "(store)");
        provider.Current.Should().BeSameAs(before, "a failed persist must NOT advance Current");
        onChange.Should().Be(0, "no event when nothing was persisted");
    }

    [Fact]
    public void A_faulty_OnChange_subscriber_does_not_break_delivery_to_others()
    {
        File.WriteAllText(yamlPath, LabYaml);
        using var provider = NewProvider(configPath: yamlPath);
        int good = 0;
        using var _ = provider.OnChange(_ => throw new InvalidOperationException("boom"));
        using var __ = provider.OnChange(_ => good++);

        var candidate = provider.Current with { Identity = provider.Current.Identity with { Grid = "JO01aa" } };
        provider.TryApply(candidate, out var errs).Should().BeTrue();
        errs.Should().BeEmpty();

        good.Should().Be(1, "a throwing subscriber must not starve the others");
    }

    public void Dispose()
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>A store whose row is always absent (so the provider boots via its
    /// migrate-from-YAML path, setting Current to the import) and whose every Save fails —
    /// the wedged-pdn.db case for the persist-before-advance contract.</summary>
    private sealed class SaveFailsStore : ISqliteConfigStore
    {
        public (NodeConfig Config, int SchemaVer)? Load() => null;

        public bool Save(NodeConfig config) => false;   // wedged db: every persist fails
    }
}
