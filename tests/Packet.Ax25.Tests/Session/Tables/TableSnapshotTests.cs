using System.Text;
using AwesomeAssertions;
using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using Xunit;

namespace Packet.Ax25.Tests.Session.Tables;

/// <summary>
/// The checked-in snapshot of every arm in the tables packet.net runs: the six data-link states,
/// the management data-link states Ready and Negotiating, their saves, the figure C4.7
/// subroutine paths, and the six management data-link subroutine pages it watches but does not
/// run. One line per arm (state, event, guard, actions in order with their shape kind, next state,
/// loops and undefined branches), without generated ids or arm-list order, so a changed action
/// order, guard, next state or binding fails with an arm-level diff even when every verb is already
/// bound. Arms within a state are sorted by text, which relies on arms for the same event being
/// mutually exclusive; DataLinkSmokeHarness.AssertTransitionFiresAsDeclared checks that unique
/// guard match. A rule that only renumbers ids, arm-list order or guard conjunct order does not
/// fail. Regenerate deliberately with PDN_UPDATE_TABLE_SNAPSHOT=1; CI never sets it.
/// </summary>
public sealed class TableSnapshotTests
{
    private const string SnapshotRelativePath = "tests/Packet.Ax25.Tests/Session/Tables/ax25-tables.snapshot.txt";

    [Fact]
    public void The_run_tables_match_the_checked_in_snapshot()
    {
        string snapshotPath = Path.Combine(FindRepoRoot(), SnapshotRelativePath.Replace('/', Path.DirectorySeparatorChar));
        string actual = Render();

        if (string.Equals(Environment.GetEnvironmentVariable("PDN_UPDATE_TABLE_SNAPSHOT"), "1", StringComparison.Ordinal))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(snapshotPath)!);
            File.WriteAllText(snapshotPath, actual, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return;
        }

        string expected = File.Exists(snapshotPath)
            ? File.ReadAllText(snapshotPath).Replace("\r\n", "\n", StringComparison.Ordinal)
            : string.Empty;

        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new Xunit.Sdk.XunitException(
                $"the AX.25 tables packet.net runs differ from the snapshot (Packet.Ax25.Sdl {TableArm.PackageVersion}). " +
                "Review the arm-level diff; if the change is expected, regenerate deliberately with " +
                $"PDN_UPDATE_TABLE_SNAPSHOT=1 and commit {SnapshotRelativePath}.{Environment.NewLine}" +
                Diff(expected, actual));
        }
    }

    internal static string Render()
    {
        var lines = new List<string>
        {
            "# AX.25 2.3 run-table snapshot for packet.net. Regenerate with PDN_UPDATE_TABLE_SNAPSHOT=1.",
            "# kind | table | name | guard | actions | next | loops | undefined branches",
            "[run]",
        };

        foreach (var state in Ax25TableSurface.RunStates)
        {
            foreach (var saved in state.Saves.OrderBy(e => e.ToString(), StringComparer.Ordinal))
            {
                lines.Add($"saves | {state.State} | {saved} | - | - | - | - | -");
            }

            var arms = state.Transitions
                .Select(t => $"arm | {t.From} | {t.On} | {GuardText(t.Guard)} | {ActionsText(t.Actions)} | {t.Next} | {LoopsText(t.Loops)} | {UndefinedText(t.UndefinedBranches)}")
                .OrderBy(line => line, StringComparer.Ordinal);
            lines.AddRange(arms);
        }

        foreach (var sub in Ax25TableSurface.DataLinkSubroutinesPage.Subroutines)
        {
            foreach (var path in sub.Paths)
            {
                lines.Add(
                    $"subroutine | {Ax25TableSurface.DataLinkSubroutinesPage.ClassName} | {sub.Name} | " +
                    $"{GuardText(path.Guard)} | {ActionsText(path.Actions)} | - | {LoopsText(path.Loops)} | -");
            }
        }

        lines.Add("[watched]");
        foreach (var page in Ax25TableSurface.WatchedMdlSubroutinePages)
        {
            foreach (var sub in page.Subroutines)
            {
                foreach (var path in sub.Paths)
                {
                    lines.Add(
                        $"subroutine | {page.ClassName} | {sub.Name} | " +
                        $"{GuardText(path.Guard)} | {ActionsText(path.Actions)} | - | {LoopsText(path.Loops)} | -");
                }
            }
        }

        return string.Join('\n', lines) + "\n";
    }

    private static string GuardText(IReadOnlyList<GuardTerm>? guard) => guard is null || guard.Count == 0
        ? "-"
        : string.Join("&", guard
            .OrderBy(t => t.Atom.ToString(), StringComparer.Ordinal)
            .ThenBy(t => t.Negate)
            .Select(t => (t.Negate ? "!" : "") + t.Atom));

    private static string ActionsText(IReadOnlyList<ActionStep> actions) => actions.Count == 0
        ? "-"
        : string.Join(" -> ", actions.Select(a => $"{a.Verb}({a.Kind})"));

    private static string LoopsText(IReadOnlyList<LoopRange> loops) => loops.Count == 0
        ? "-"
        : string.Join(";", loops.Select(l =>
            $"{l.Start}+{l.Length}:{(l.Predicate.Negate ? "!" : "")}{l.Predicate.Atom}:{(l.TestAtEnd ? "tail" : "head")}"));

    private static string UndefinedText(IReadOnlyList<UndefinedSpecBranch>? branches) =>
        branches is null || branches.Count == 0
            ? "-"
            : string.Join(";", branches.Select(b =>
                $"{b.DecisionId}:{(string.IsNullOrWhiteSpace(b.Question) ? "" : b.Question + ":")}{b.Predicate}"));

    private static string Diff(string expected, string actual)
    {
        var e = expected.Length == 0 ? Array.Empty<string>() : expected.TrimEnd('\n').Split('\n');
        var a = actual.TrimEnd('\n').Split('\n');
        int n = e.Length, m = a.Length;
        var lcs = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
        {
            for (int j = m - 1; j >= 0; j--)
            {
                lcs[i, j] = e[i] == a[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("--- snapshot");
        sb.AppendLine("+++ actual");
        int x = 0, y = 0;
        while (x < n || y < m)
        {
            if (x < n && y < m && e[x] == a[y])
            {
                x++;
                y++;
            }
            else if (y < m && (x == n || lcs[x, y + 1] >= lcs[x + 1, y]))
            {
                sb.Append("+ ").AppendLine(a[y++]);
            }
            else if (x < n)
            {
                sb.Append("- ").AppendLine(e[x++]);
            }
        }

        return sb.ToString();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Packet.NET.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
