using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlackRavenLauncher;

internal static class Program
{
    private const string Id = "InstallerSmoke";
    private const string Pak = "Content/Paks/WindowsNoEditor/InstallerSmoke.pak";
    private const string Sig = "Content/Paks/WindowsNoEditor/InstallerSmoke.sig";
    private const string UrlRoot = "https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/main/files/plugins/";
    private const string VersionOne = "1.0.0";
    private const string VersionTwo = "1.0.1";

    private sealed record Payload(string Path, byte[] Bytes);

    private static async Task<int> Main()
    {
        (string Name, Func<Task> Test)[] cases =
        [
            ("paired content-only fixture installs to Mods and preserves other files", AcceptPairedPayloadAsync),
            ("unsigned PAK content installs without a .sig file", AcceptUnsignedAsync),
            ("GitHub LFS media URLs are validated and accepted", AcceptGitHubMediaAsync),
            ("orphan signature sidecars are rejected", RejectOrphanSignatureAsync),
            ("unsafe names and platform layout rejected before filesystem access", RejectUnsafeCatalogAsync),
            ("download integrity failure leaves installed version and unrelated files unchanged", RollbackBadDownloadAsync),
            ("failure between commit renames restores original plugin", RestoreAfterCommitFaultAsync),
            ("same-ID unmanaged folder is retained unchanged", RefuseUnmanagedAsync),
            ("cancellation leaves no committed target", LeaveNoTargetOnCancellationAsync),
            ("unconfigured game root rejected without modifying files", RejectWrongRootAsync)
        ];
        var failures = 0;
        foreach (var (name, test) in cases)
        {
            try
            {
                await test();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                ++failures;
                Console.Error.WriteLine($"FAIL {name}: {ex}");
            }
        }
        Console.WriteLine($"{cases.Length - failures}/{cases.Length} passed. No game, real PAK or genuine signature used.");
        return failures == 0 ? 0 : 1;
    }

    private static Payload[] Fixture(string version) =>
    [
        new($"{Id}.uplugin", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            FileVersion = 3, Version = 1, VersionName = version,
            FriendlyName = "Installer smoke fixture", CanContainContent = true, Modules = Array.Empty<string>()
        }))),
        new("Config/Engine.ini", Text("; harmless test configuration\n")),
        new("Config/Game.ini", Text("; harmless test configuration\n")),
        new(Pak, Text("fixture-payload-" + version)),
        new(Sig, Text("test-sidecar-bytes-" + version))
    ];

    private static byte[] Text(string value) => Encoding.UTF8.GetBytes(value);
    private static string Url(string relativePath) => UrlRoot + Id + "/" + relativePath;
    private static string Catalog(Payload[] data, string version = VersionOne) =>
        JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            plugins = new[] { new
            {
                id = Id, version,
                files = data.Select(f => new
                {
                    path = f.Path, url = Url(f.Path), sha256 = Convert.ToHexString(SHA256.HashData(f.Bytes)), size = f.Bytes.LongLength
                }).ToArray()
            } }
        });

    private static PluginPackage Package(Payload[] data, string version = VersionOne) =>
        PluginInstaller.ValidateCatalog(Catalog(data, version)).Single();

    private static Task Install(Sandbox box, PluginPackage package, HttpClient client, CancellationToken token = default) =>
        PluginInstaller.InstallAsync(box.InstallSelection, package, client, null, token);

    private static async Task AcceptPairedPayloadAsync()
    {
        using var box = new Sandbox();
        var data = Fixture(VersionOne);
        var package = Package(data);
        using var fake = new FakeHttp(data);
        using var client = PluginInstaller.CreateTestHttpClient(fake);

        await Install(box, package, client);

        foreach (var item in data)
            Assert(File.ReadAllBytes(box.Destination(item.Path)).SequenceEqual(item.Bytes), $"Unexpected installed bytes: {item.Path}");
        Assert(!Directory.Exists(Path.Combine(box.Game, "Content", "Paks", "~mods", Id)), "The plugin was copied into the legacy tree");
        box.AssertUnrelated();
    }

    private static async Task AcceptUnsignedAsync()
    {
        var noSig = Fixture(VersionOne).Where(x => x.Path != Sig).ToArray();
        using var box = new Sandbox();
        using var client = PluginInstaller.CreateTestHttpClient(new FakeHttp(noSig));
        await Install(box, Package(noSig), client);
        foreach (var item in noSig)
            Assert(File.ReadAllBytes(box.Destination(item.Path)).SequenceEqual(item.Bytes), $"Incorrect installed bytes: {item.Path}");
        Assert(!File.Exists(box.Destination(Sig)), "Unexpected signature appeared");
        box.AssertUnrelated();
    }

    private static async Task AcceptGitHubMediaAsync()
    {
        using var box = new Sandbox();
        var files = Fixture(VersionOne).Where(x => x.Path != Sig).ToArray();
        using var client = PluginInstaller.CreateTestHttpClient(new FakeHttp(files));
        var pakUrl = "https://media.githubusercontent.com/media/vitalyar300-dot/BlackRaven-Mods/main/files/plugins/" + Id + "/" + Pak;
        var package = Package(files);
        var changed = package with
        {
            Files = package.Files.Select(file => file.Path == Pak ? file with { Url = pakUrl } : file).ToArray()
        };
        var catalogJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            plugins = new[] { new
            {
                id = Id, version = VersionOne,
                files = changed.Files.Select(f => new { path = f.Path, url = f.Url, sha256 = f.Sha256, size = f.Size })
            } }
        });
        var parsed = PluginInstaller.ValidateCatalog(catalogJson).Single();
        using var mixedClient = PluginInstaller.CreateTestHttpClient(new FakeHttp(files, substituteMedia: true));
        await Install(box, parsed, mixedClient);
        Assert(File.Exists(box.Destination(Pak)), "LFS PAK not installed");
        box.AssertUnrelated();
    }

    private static Task RejectOrphanSignatureAsync()
    {
        var noSig = Fixture(VersionOne).Where(x => x.Path != Sig).ToArray();
        RejectCatalog(noSig.Append(new("Content/Paks/WindowsNoEditor/Unrelated.sig", Text("test-sidecar"))).ToArray(),
            "catalog with a signature for a different file");
        return Task.CompletedTask;
    }

    private static Task RejectUnsafeCatalogAsync()
    {
        var data = Fixture(VersionOne);
        RejectCatalog(data.Append(new("Config/../Game.ini", Text("invalid relative path"))).ToArray(), "parent path");
        RejectCatalog(data.Append(new("/absolute.pak", Text("invalid absolute path"))).ToArray(), "absolute path");
        RejectCatalog(data.Append(new("Content/Paks/WindowsNoEditor/installerSMOKE.pak", Text("duplicate name"))).ToArray(), "case-insensitive collision");
        RejectCatalog(data.Append(new("Content/Paks/WindowsNoEditor/Helper.exe", Text("forbidden extension"))).ToArray(), "executable payload");
        RejectCatalog(data.Select(x => x with { Path = x.Path.Replace("WindowsNoEditor", "WindowsServer", StringComparison.Ordinal) }).ToArray(),
            "server platform payload in client catalog");
        return Task.CompletedTask;
    }

    private static async Task RollbackBadDownloadAsync()
    {
        using var box = new Sandbox();
        var originalData = Fixture(VersionOne);
        using (var initial = PluginInstaller.CreateTestHttpClient(new FakeHttp(originalData)))
            await Install(box, Package(originalData), initial);
        var before = SnapshotPlugin(box);
        var next = Fixture(VersionTwo);
        using var fake = new FakeHttp(next.Select(x => x.Path == Sig
            ? x with { Bytes = x.Bytes.Select(b => (byte)(b ^ 1)).ToArray() } : x));
        using var client = PluginInstaller.CreateTestHttpClient(fake);

        await ExpectRejectionAsync(() => Install(box, Package(next, VersionTwo), client), "same-length integrity mismatch");

        Assert(fake.Requested.Contains(Url(Sig)), "The corrupted sidecar was not fetched; integrity wasn't exercised");
        var after = SnapshotPlugin(box);
        Assert(before.OrderBy(x => x.Key).SequenceEqual(after.OrderBy(x => x.Key)), "The existing plugin changed on failed staging");
        box.AssertUnrelated();
    }

    private static async Task RestoreAfterCommitFaultAsync()
    {
        using var box = new Sandbox();
        var originalData = Fixture(VersionOne);
        using (var initial = PluginInstaller.CreateTestHttpClient(new FakeHttp(originalData)))
            await Install(box, Package(originalData), initial);
        var before = SnapshotPlugin(box);
        var next = Fixture(VersionTwo);
        using var client = PluginInstaller.CreateTestHttpClient(new FakeHttp(next));
        var reachedRenameGap = false;

        try
        {
            PluginInstaller.BeforeInstallCommitForTests = () =>
            {
                reachedRenameGap = !Directory.Exists(box.Target);
                throw new IOException("injected fixture commit failure");
            };
            await ExpectRejectionAsync(() => Install(box, Package(next, VersionTwo), client), "injected commit fault");
        }
        finally
        {
            PluginInstaller.BeforeInstallCommitForTests = null;
        }

        Assert(reachedRenameGap, "The original directory had not been moved before the injected failure");
        Assert(before.OrderBy(x => x.Key).SequenceEqual(SnapshotPlugin(box).OrderBy(x => x.Key)), "The prior plugin tree was not restored exactly");
        box.AssertUnrelated();
    }

    private static async Task RefuseUnmanagedAsync()
    {
        using var box = new Sandbox();
        Directory.CreateDirectory(box.Target);
        var file = box.Destination("manually-installed-fixture.txt");
        File.WriteAllText(file, "personal data sentinel");
        var before = SnapshotPlugin(box);
        var data = Fixture(VersionOne);
        using var fake = new FakeHttp(data);
        using var client = PluginInstaller.CreateTestHttpClient(fake);

        await ExpectRejectionAsync(() => Install(box, Package(data), client), "unmanaged target folder");

        Assert(fake.Requested.Count == 0, "A conflicting unmanaged folder was not recognized before download");
        Assert(before.OrderBy(x => x.Key).SequenceEqual(SnapshotPlugin(box).OrderBy(x => x.Key)), "Manually installed files changed");
        box.AssertUnrelated();
    }

    private static async Task LeaveNoTargetOnCancellationAsync()
    {
        using var box = new Sandbox();
        var data = Fixture(VersionOne);
        using var cancel = new CancellationTokenSource();
        using var fake = new FakeHttp(data, onRequest: () => cancel.Cancel());
        using var client = PluginInstaller.CreateTestHttpClient(fake);

        try
        {
            await Install(box, Package(data), client, cancel.Token);
            throw new InvalidOperationException("Cancelled install unexpectedly succeeded");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }

        Assert(!Directory.Exists(box.Target), "Cancelled install left a plugin installed");
        box.AssertUnrelated();
    }

    private static async Task RejectWrongRootAsync()
    {
        using var box = new Sandbox(createGameSentinel: false);
        var data = Fixture(VersionOne);
        using var fake = new FakeHttp(data);
        using var client = PluginInstaller.CreateTestHttpClient(fake);

        await ExpectRejectionAsync(() => Install(box, Package(data), client), "missing SCUM executable marker");

        Assert(fake.Requested.Count == 0 && !Directory.Exists(box.Target), "Invalid root used for download or installation");
        box.AssertUnrelated();
    }

    private static Dictionary<string, string> SnapshotPlugin(Sandbox box) =>
        Directory.GetFiles(box.Target, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(box.Target, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

    private static void RejectCatalog(Payload[] data, string description)
    {
        try { _ = Package(data); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or FormatException or JsonException)
        {
            return;
        }
        throw new InvalidOperationException($"Unexpectedly accepted {description}");
    }

    private static async Task ExpectRejectionAsync(Func<Task> install, string description)
    {
        try { await install(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or FormatException or JsonException or HttpRequestException)
        {
            return;
        }
        throw new InvalidOperationException($"Unexpectedly accepted {description}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeHttp(IEnumerable<Payload> source, Action? onRequest = null, bool substituteMedia = false) : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _files = source.ToDictionary(p =>
            substituteMedia && p.Path == Pak
                ? "https://media.githubusercontent.com/media/vitalyar300-dot/BlackRaven-Mods/main/files/plugins/" + Id + "/" + p.Path
                : Url(p.Path), p => p.Bytes);
        internal System.Collections.Concurrent.ConcurrentBag<string> Requested { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            Requested.Add(url);
            onRequest?.Invoke();
            ct.ThrowIfCancellationRequested();
            if (!_files.TryGetValue(url, out var bytes))
                throw new HttpRequestException("Unexpected fixed-fixture request");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(bytes)
            });
        }
    }

    private sealed class Sandbox : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "BlackRavenInstallerSmoke", Guid.NewGuid().ToString("N"));
        private readonly Dictionary<string, byte[]> _sentinels = new();
        internal string InstallSelection { get; }
        internal string Game { get; }
        internal string Target => Path.Combine(Game, "Mods", Id);

        internal Sandbox(bool createGameSentinel = true)
        {
            InstallSelection = Path.Combine(_root, "SteamLibrary", "steamapps", "common", "SCUM");
            Game = Path.Combine(InstallSelection, "SCUM");
            if (createGameSentinel)
                Sentinel("Binaries/Win64/SCUM.exe", "Plain text marker; do not run.");
            Sentinel("Content/Paks/stock-marker.pak", "stock sentinel");
            Sentinel("Content/Paks/~mods/legacy-marker.pak", "legacy sentinel");
            Sentinel($"Content/Paks/~mods/{Id}.pak", "same-stem legacy sentinel");
            Sentinel("Mods/ManualPlugin/Config/Game.ini", "unrelated plugin sentinel");
        }

        internal string Destination(string path) => Path.Combine(Target, path.Replace('/', Path.DirectorySeparatorChar));

        private void Sentinel(string relative, string data)
        {
            var path = Path.Combine(Game, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _sentinels[path] = Text(data);
            File.WriteAllBytes(path, _sentinels[path]);
        }

        internal void AssertUnrelated()
        {
            foreach (var (file, before) in _sentinels)
                Assert(File.Exists(file) && File.ReadAllBytes(file).SequenceEqual(before), $"Unrelated sentinel changed: {Path.GetFileName(file)}");
        }

        public void Dispose()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
    }
}
