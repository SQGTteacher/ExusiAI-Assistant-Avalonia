using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ExusiAI.TestSupport;

namespace ExusiAI.ClassIsland.Tests;

/// <summary>r82 P1-B：认领、拒绝和释放均核实同一工作区身份；反例只在自建可销毁沙箱中执行。</summary>
[Collection("OwnedWorkspaceEnvironment")]
public sealed class OwnedTestWorkspaceOwnershipTests
{
    private sealed class EnvironmentScope : IDisposable
    {
        private readonly Dictionary<string, string?> saved = new();
        public EnvironmentScope(string manifest, string runRoot, string date)
        {
            foreach (var key in new[] { OwnedTestWorkspace.PreparedPoolEnvironmentVariable, OwnedTestWorkspace.IndependentRunRootEnvironmentVariable, OwnedTestWorkspace.RunDateEnvironmentVariable })
                saved[key] = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(OwnedTestWorkspace.PreparedPoolEnvironmentVariable, manifest);
            Environment.SetEnvironmentVariable(OwnedTestWorkspace.IndependentRunRootEnvironmentVariable, runRoot);
            Environment.SetEnvironmentVariable(OwnedTestWorkspace.RunDateEnvironmentVariable, date);
        }
        public void Dispose()
        {
            foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }

    private sealed class PreparedFixture
    {
        public required string Role { get; init; }
        public required string RunRoot { get; init; }
        public required string SlotRoot { get; init; }
        public required string MarkerPath { get; init; }
        public required string ManifestPath { get; init; }
        public required string OldDate { get; init; }
        public required Dictionary<string, object?> Marker { get; init; }
        public required Dictionary<string, object?> Manifest { get; init; }
        public required List<Dictionary<string, object?>> Slots { get; init; }
        public void WriteMarker() => File.WriteAllText(MarkerPath, JsonSerializer.Serialize(Marker));
        public void WriteManifest() => File.WriteAllText(ManifestPath, JsonSerializer.Serialize(Manifest));
        public EnvironmentScope UseEnvironment(string? manifestPath = null, string? runRoot = null, string? date = null)
            => new(manifestPath ?? ManifestPath, runRoot ?? RunRoot, date ?? OldDate);
    }

    private static PreparedFixture Prepare(OwnedTestWorkspace sandbox, string area, string role = "homework-linked-old")
    {
        var runRoot = sandbox.EnsureDirectory(area + "/run");
        var fixtures = sandbox.EnsureDirectory(area + "/run/fixtures");
        var root = Path.Combine(fixtures, role + "-" + Guid.NewGuid().ToString("D"));
        Directory.CreateDirectory(root);
        var nonce = Guid.NewGuid().ToString("D");
        var oldDate = DateOnly.FromDateTime(DateTime.Today).AddDays(-400).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var marker = new Dictionary<string, object?>
        {
            ["formatVersion"] = 1, ["owner"] = "r81-parent-runner", ["role"] = role,
            ["root"] = root, ["nonce"] = nonce, ["oldDate"] = oldDate,
        };
        var markerPath = Path.Combine(root, OwnedTestWorkspace.MarkerFileName);
        File.WriteAllText(markerPath, JsonSerializer.Serialize(marker));
        File.WriteAllText(Path.Combine(root, "sentinel.txt"), "未经认领不得改动的父进程哨兵 " + area);
        var slot = new Dictionary<string, object?> { ["role"] = role, ["root"] = root, ["nonce"] = nonce, ["oldDate"] = oldDate };
        var slots = new List<Dictionary<string, object?>> { slot };
        var manifest = new Dictionary<string, object?>
        {
            ["formatVersion"] = 1, ["runRoot"] = runRoot, ["runDate"] = oldDate,
            ["slots"] = slots,
        };
        var manifestPath = Path.Combine(runRoot, "ntfs-pool.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest));
        return new() { Role = role, RunRoot = runRoot, SlotRoot = root, MarkerPath = markerPath, ManifestPath = manifestPath,
            OldDate = oldDate, Marker = marker, Manifest = manifest, Slots = slots };
    }

    private static void AssertRejectedBeforeClaim(PreparedFixture fixture, Action tamper)
    {
        tamper();
        var before = OwnedTestWorkspace.CaptureOwnedTree(fixture.RunRoot);
        using (fixture.UseEnvironment())
        {
            var failure = Assert.Throws<InvalidOperationException>(() => OwnedTestWorkspace.Adopt(fixture.Role));
            Assert.NotEmpty(failure.Message);
        }
        Assert.Equal(before, OwnedTestWorkspace.CaptureOwnedTree(fixture.RunRoot));
        Assert.False(Directory.EnumerateFiles(fixture.RunRoot, OwnedTestWorkspace.ClaimFileName, SearchOption.AllDirectories).Any(), "拒绝路径不得在任何目录留下认领凭据");
    }

    [NtfsFact]
    public void Adopt_TamperedManifestOrMarker_RejectsBeforeWritingClaimAndLeavesTreeUnchanged()
    {
        using var sandbox = OwnedTestWorkspace.Create("adopt-tamper");
        var missingMarker = Prepare(sandbox, "missing-marker");
        AssertRejectedBeforeClaim(missingMarker, () => File.Delete(missingMarker.MarkerPath));

        var wrongOwner = Prepare(sandbox, "wrong-owner");
        AssertRejectedBeforeClaim(wrongOwner, () => { wrongOwner.Marker["owner"] = "foreign-owner"; wrongOwner.WriteMarker(); });

        var wrongNonce = Prepare(sandbox, "wrong-nonce");
        AssertRejectedBeforeClaim(wrongNonce, () => { wrongNonce.Marker["nonce"] = Guid.NewGuid().ToString("D"); wrongNonce.WriteMarker(); });

        var wrongRole = Prepare(sandbox, "wrong-role");
        AssertRejectedBeforeClaim(wrongRole, () => { wrongRole.Marker["role"] = "other-role"; wrongRole.WriteMarker(); });

        var wrongMarkerRoot = Prepare(sandbox, "marker-root");
        AssertRejectedBeforeClaim(wrongMarkerRoot, () => { wrongMarkerRoot.Marker["root"] = sandbox.EnsureDirectory("other-root"); wrongMarkerRoot.WriteMarker(); });

        var wrongFormat = Prepare(sandbox, "bad-format");
        AssertRejectedBeforeClaim(wrongFormat, () => { wrongFormat.Manifest["formatVersion"] = 999; wrongFormat.WriteManifest(); });

        var wrongRoot = Prepare(sandbox, "wrong-run-root");
        AssertRejectedBeforeClaim(wrongRoot, () => { wrongRoot.Manifest["runRoot"] = sandbox.EnsureDirectory("attacker-run"); wrongRoot.WriteManifest(); });

        var badDate = Prepare(sandbox, "bad-date");
        AssertRejectedBeforeClaim(badDate, () => { badDate.Manifest["runDate"] = "2026-02-30"; badDate.Slots[0]["oldDate"] = "2026-02-30"; badDate.WriteManifest(); });
        using (badDate.UseEnvironment(date: "2026-02-30"))
        {
            Assert.Throws<InvalidOperationException>(() => OwnedTestWorkspace.Adopt(badDate.Role));
        }

        var duplicateNonce = Prepare(sandbox, "duplicate-nonce");
        AssertRejectedBeforeClaim(duplicateNonce, () =>
        {
            var copy = new Dictionary<string, object?>(duplicateNonce.Slots[0]);
            copy["root"] = Path.Combine(duplicateNonce.RunRoot, "fixtures", duplicateNonce.Role + "-" + Guid.NewGuid().ToString("D"));
            duplicateNonce.Slots.Add(copy);
            duplicateNonce.WriteManifest();
        });

        var badSlot = Prepare(sandbox, "bad-slot");
        AssertRejectedBeforeClaim(badSlot, () =>
        {
            badSlot.Slots[0]["root"] = Path.Combine(badSlot.RunRoot, "fixtures", "not-role-guid");
            badSlot.WriteManifest();
        });
    }

    [NtfsFact]
    public void Adopt_ReparsePointSlotRoot_RejectedWithoutFollowingOrWritingClaim()
    {
        using var sandbox = OwnedTestWorkspace.Create("adopt-reparse");
        const string role = "atomic-linked";
        var fixture = Prepare(sandbox, "reparse", role);
        Directory.Delete(fixture.SlotRoot, recursive: true);
        var target = sandbox.EnsureDirectory("reparse/reparse-backed-target");
        File.WriteAllText(Path.Combine(target, "sentinel.txt"), "真实 junction 指向的自有哨兵");
        var targetMarker = new Dictionary<string, object?>(fixture.Marker);
        targetMarker["root"] = fixture.SlotRoot;
        File.WriteAllText(Path.Combine(target, OwnedTestWorkspace.MarkerFileName), JsonSerializer.Serialize(targetMarker));
        fixture.Slots[0]["root"] = fixture.SlotRoot;
        fixture.WriteManifest();
        sandbox.CreateJunction("reparse/run/fixtures/" + Path.GetFileName(fixture.SlotRoot), "reparse/reparse-backed-target");
        var before = OwnedTestWorkspace.CaptureOwnedTree(target);
        using (fixture.UseEnvironment())
        {
            Assert.Throws<InvalidOperationException>(() => OwnedTestWorkspace.Adopt(role));
        }
        Assert.Equal(before, OwnedTestWorkspace.CaptureOwnedTree(target));
        Assert.False(File.Exists(Path.Combine(target, OwnedTestWorkspace.ClaimFileName)));
    }

    [NtfsFact]
    public void Release_ReplacedRootMarkerOrClaim_FailsClosedBeforeDeletingSentinel()
    {
        var previousDiagnostics = Environment.GetEnvironmentVariable(OwnedTestWorkspace.OwnershipDiagnosticsEnvironmentVariable);
        var previousRunId = Environment.GetEnvironmentVariable(OwnedTestWorkspace.RunIdEnvironmentVariable);
        // 反例故意触发拒绝，但不是被测运行的真实故障；不为它们写生产式拒绝证据，避免污染 runner 失败归因。
        Environment.SetEnvironmentVariable(OwnedTestWorkspace.OwnershipDiagnosticsEnvironmentVariable, null);
        Environment.SetEnvironmentVariable(OwnedTestWorkspace.RunIdEnvironmentVariable, null);
        try
        {
        var cases = new[] { "replaced-root", "marker-tampered", "claim-tampered", "replaced-by-reparse" };
        foreach (var variant in cases)
        {
            var workspace = OwnedTestWorkspace.Create("release-" + variant.Replace('-', '_'));
            var root = workspace.Root;
            string? moved = null;
            string? decoy = null;
            try
            {
                var sentinel = Path.Combine(root, "sentinel.txt");
                File.WriteAllText(sentinel, "释放核验失败时必须原样保留的哨兵 " + variant);
                if (variant == "replaced-root")
                {
                    moved = root + "-original";
                    Directory.Move(root, moved);
                    Directory.CreateDirectory(root);
                    File.WriteAllText(sentinel, "冒充根的新普通目录哨兵");
                }
                else if (variant == "marker-tampered")
                {
                    var marker = JsonSerializer.Deserialize<Dictionary<string, object?>>(File.ReadAllText(workspace.MarkerPath))!;
                    marker["nonce"] = Guid.NewGuid().ToString("D");
                    File.WriteAllText(workspace.MarkerPath, JsonSerializer.Serialize(marker));
                }
                else if (variant == "claim-tampered")
                {
                    File.WriteAllText(workspace.ClaimPath, "{\"formatVersion\":1,\"owner\":\"foreign\",\"token\":\"forged\"}");
                }
                else
                {
                    moved = root + "-original";
                    Directory.Move(root, moved);
                    decoy = root + "-junction-target";
                    Directory.CreateDirectory(decoy);
                    File.WriteAllText(Path.Combine(decoy, "sentinel.txt"), "junction 指向的另一个自有哨兵");
                    var start = new ProcessStartInfo("cmd.exe", "/d /c mklink /J \"" + root + "\" \"" + decoy + "\"") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                    using var process = Process.Start(start)!;
                    var stderr = process.StandardError.ReadToEnd();
                    process.WaitForExit();
                    Assert.True(process.ExitCode == 0, stderr);
                }
                var sentinelAfterTamper = File.ReadAllText(variant == "replaced-by-reparse" ? Path.Combine(decoy!, "sentinel.txt") : variant == "replaced-root" ? sentinel : sentinel);

                var failure = Assert.Throws<InvalidOperationException>(() => workspace.Release());

                Assert.Contains("所有权核验失败", failure.Message);
                if (variant == "replaced-by-reparse") Assert.True(Directory.Exists(decoy));
                else Assert.True(Directory.Exists(root));
                var checkPath = variant == "replaced-by-reparse" ? Path.Combine(decoy!, "sentinel.txt") : sentinel;
                Assert.Equal(sentinelAfterTamper, File.ReadAllText(checkPath));
                if (variant == "claim-tampered") Assert.Contains("foreign", File.ReadAllText(workspace.ClaimPath));
            }
            finally
            {
                // 测试拥有整个沙箱；释放核验失败后由测试自行摘除故意制造的链接，再清掉其自有目录，不再次调用工作区 Release。
                if (variant == "replaced-by-reparse")
                {
                    if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) Directory.Delete(root, recursive: false);
                }
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                if (moved is not null && Directory.Exists(moved)) Directory.Delete(moved, recursive: true);
                if (decoy is not null && Directory.Exists(decoy)) Directory.Delete(decoy, recursive: true);
            }
        }
        }
        finally
        {
            Environment.SetEnvironmentVariable(OwnedTestWorkspace.OwnershipDiagnosticsEnvironmentVariable, previousDiagnostics);
            Environment.SetEnvironmentVariable(OwnedTestWorkspace.RunIdEnvironmentVariable, previousRunId);
        }
    }

    [NtfsFact]
    public void Release_OwnershipFailure_WritesOnlySanitizedMetadataOutsideSlot()
    {
        var processRunRoot = Environment.GetEnvironmentVariable(OwnedTestWorkspace.IndependentRunRootEnvironmentVariable);
        Assert.False(string.IsNullOrWhiteSpace(processRunRoot), "本专项经 runner 执行时才有父进程运行根");
        var diagnostics = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(processRunRoot!))!, "exusi-refusal-unit-" + Guid.NewGuid().ToString("N"));
        var previousDiagnostics = Environment.GetEnvironmentVariable(OwnedTestWorkspace.OwnershipDiagnosticsEnvironmentVariable);
        var previousRunId = Environment.GetEnvironmentVariable(OwnedTestWorkspace.RunIdEnvironmentVariable);
        var runId = "unit-" + Guid.NewGuid().ToString("N");
        var workspace = OwnedTestWorkspace.Create("refusal-record");
        var root = workspace.Root;
        const string privateSentinel = "SENTINEL_BUSINESS_CONTENT_NEVER_COPY_TO_REFUSAL";
        try
        {
            File.WriteAllText(Path.Combine(root, "sentinel.txt"), privateSentinel);
            var marker = JsonSerializer.Deserialize<Dictionary<string, object?>>(File.ReadAllText(workspace.MarkerPath))!;
            marker["nonce"] = Guid.NewGuid().ToString("D");
            File.WriteAllText(workspace.MarkerPath, JsonSerializer.Serialize(marker));
            Environment.SetEnvironmentVariable(OwnedTestWorkspace.OwnershipDiagnosticsEnvironmentVariable, diagnostics);
            Environment.SetEnvironmentVariable(OwnedTestWorkspace.RunIdEnvironmentVariable, runId);

            var failure = Assert.Throws<InvalidOperationException>(() => workspace.Release());

            Assert.Contains("所有权核验失败", failure.Message);
            Assert.True(Directory.Exists(root), "子工作区拒绝释放必须保留自身槽位现场");
            Assert.Equal(privateSentinel, File.ReadAllText(Path.Combine(root, "sentinel.txt")));
            var file = Assert.Single(Directory.GetFiles(diagnostics, "ownership-refusal-*.json"));
            var json = File.ReadAllText(file);
            Assert.DoesNotContain(privateSentinel, json);
            Assert.DoesNotContain(root, json, StringComparison.OrdinalIgnoreCase);
            using var document = JsonDocument.Parse(json);
            var record = document.RootElement;
            Assert.Equal("exusi-owned-workspace-refusal-v1", record.GetProperty("schema").GetString());
            Assert.Equal(runId, record.GetProperty("runId").GetString());
            Assert.Equal(Environment.ProcessId, record.GetProperty("processId").GetInt32());
            Assert.Equal(Path.GetFileName(root), record.GetProperty("slotId").GetString());
            Assert.Equal(workspace.OwnershipNonce.ToString("D"), record.GetProperty("slotNonce").GetString());
            Assert.Equal("r81-fixture", record.GetProperty("owner").GetString());
            Assert.Equal("release-ownership-verification-failed", record.GetProperty("reasonCode").GetString());
            Assert.Contains("所有权核验失败", record.GetProperty("reason").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(OwnedTestWorkspace.OwnershipDiagnosticsEnvironmentVariable, previousDiagnostics);
            Environment.SetEnvironmentVariable(OwnedTestWorkspace.RunIdEnvironmentVariable, previousRunId);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(diagnostics)) Directory.Delete(diagnostics, recursive: true);
        }
    }

    [NtfsFact]
    public void CreateAndAdopt_ValidOwnedWorkspaces_ClaimAndReleaseNormally()
    {
        var created = OwnedTestWorkspace.Create("valid-create");
        var createdRoot = created.Root;
        created.WriteFile("owned.txt", "自建工作区哨兵");
        Assert.True(File.Exists(created.MarkerPath));
        Assert.True(File.Exists(created.ClaimPath));
        created.Release();
        Assert.False(Directory.Exists(createdRoot));
        Assert.True(created.OwnsNothingForTests);

        using var sandbox = OwnedTestWorkspace.Create("valid-adopt");
        var fixture = Prepare(sandbox, "positive");
        using (fixture.UseEnvironment())
        {
            var adopted = OwnedTestWorkspace.Adopt(fixture.Role);
            Assert.Equal(fixture.SlotRoot, adopted.Root);
            Assert.True(File.Exists(adopted.ClaimPath));
            adopted.WriteFile("owned.txt", "认领后由本实例写入的哨兵");
            adopted.Release();
            Assert.False(Directory.Exists(fixture.SlotRoot));
            Assert.True(adopted.OwnsNothingForTests);
        }
        Assert.True(Directory.Exists(fixture.RunRoot), "只释放已认领槽位，父进程运行根与其他清单内容仍在");
        Assert.True(File.Exists(fixture.ManifestPath));
    }
}
