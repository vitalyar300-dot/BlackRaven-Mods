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
            ("removal parks only recorded verified install intact outside Mods and is idempotent", RemoveKnownAsync),
            ("removal leaves missing Mods untouched", RemoveNoModsAsync),
            ("removal skips pre-0.4.20 receipts", PreserveOldReceiptAsync),
            ("edited, extra, missing or unrecognized receipt files are preserved", RefuseChangedReceiptFilesAsync),
            ("interrupted removal restores the entire original folder", RestoreRemovalFaultAsync),
            ("removal cannot race another launcher transaction", RefuseOccupiedLockAsync),
            ("post-staging cancellation restores the original install", RefuseRemovalCancelledAsync),
            ("empty approved catalog prepares only the automatic Mods directory", PrepareModsWithEmptyCatalogAsync),
            ("paired content-only fixture installs to Mods and preserves other files", AcceptPairedPayloadAsync),
            ("unsigned PAK content installs without a .sig file", AcceptUnsignedAsync),
            ("registry-only content plugin installs exact payload; invalid registry layout denied", AcceptRegistryOnlyAsync),
            ("GitHub LFS media URLs are validated and accepted", AcceptGitHubMediaAsync),
            ("main catalog accepts files pinned to one immutable commit", AcceptPinnedCommitCatalogAsync),
            ("excluded pacodezda is hidden from catalogs and blocked during direct install", ExcludeOutfitPluginAsync),
            ("main catalog rejects mutable or inconsistent plugin refs", RejectUntrustedCatalogRefAsync),
            ("orphan signature sidecars are rejected", RejectOrphanSignatureAsync),
            ("unsafe names and platform layout rejected before filesystem access", RejectUnsafeCatalogAsync),
            ("unchanged plugin makes no download and does not replace live directory", SkipCurrentPluginAsync),
            ("plugin update downloads only changed files and removes obsolete files", UpdateChangedPluginAsync),
            ("PAK sync skips current, replaces outdated and installs missing files", UpdateChangedPaksAsync),
            ("download integrity failure leaves installed version and unrelated files unchanged", RollbackBadDownloadAsync),
            ("failure between commit renames restores original plugin", RestoreAfterCommitFaultAsync),
            ("same-ID unmanaged folder is retained unchanged", RefuseUnmanagedAsync),
            ("identical manual install is adopted without disturbing its contents", AdoptMatchingManualAsync),
            ("cancellation leaves no committed target", LeaveNoTargetOnCancellationAsync),
            ("unconfigured game root rejected without modifying files", RejectWrongRootAsync)
            ,("combined installed count includes PAK files and plugin folders", CountBothModDirectoriesAsync)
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

    private static async Task InstallFixture(Sandbox box)
    {
        var data = Fixture(VersionOne);
        using var c = PluginInstaller.CreateTestHttpClient(new FakeHttp(data));
        await Install(box,Package(data),c);
    }

    private static Task CountBothModDirectoriesAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "blackraven-count-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paks = Path.Combine(root, "SCUM", "Content", "Paks", "~mods");
            var mods = Path.Combine(root, "SCUM", "Mods");
            Directory.CreateDirectory(paks);
            Directory.CreateDirectory(Path.Combine(mods, "plavilna"));
            Directory.CreateDirectory(Path.Combine(mods, "pacodezda"));
            File.WriteAllText(Path.Combine(paks, "first.pak"), "1");
            File.WriteAllText(Path.Combine(paks, "second.pak"), "2");
            File.WriteAllText(Path.Combine(paks, "first.sig"), "signature");
            File.WriteAllText(Path.Combine(mods, "plavilna", "plavilna.uplugin"), "{}");
            File.WriteAllText(Path.Combine(mods, "pacodezda", "pacodezda.uplugin"), "{}");
            Assert(PakInstaller.CountInstalled(root) == 4, "Combined mod count should be 2 PAKs plus 2 plugins");
            File.Delete(Path.Combine(mods, "pacodezda", "pacodezda.uplugin"));
            Assert(PakInstaller.CountInstalled(root) == 3, "Folder without .uplugin must not count");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    private static async Task RemoveKnownAsync()
    {
        using var box = new Sandbox();
        await InstallFixture(box);
        var before=SnapshotPlugin(box);
        Assert(await PluginInstaller.RemoveManagedAsync(box.InstallSelection) == 1, "Did not remove one managed plugin");
        Assert(!Directory.Exists(box.Target), "Managed folder retained");
        var vault=PluginInstaller.GetRemovedModsDirectory(box.InstallSelection);
        var backup=Path.Combine(Directory.GetDirectories(vault).Single(),Id);
        Assert(!backup.StartsWith(Path.Combine(box.Game,"Mods"),StringComparison.OrdinalIgnoreCase),"Recovery folder is discoverable by game");
        var saved=Directory.GetFiles(backup,"*",SearchOption.AllDirectories)
            .ToDictionary(f=>Path.GetRelativePath(backup,f),f=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));
        Assert(before.OrderBy(x=>x.Key).SequenceEqual(saved.OrderBy(x=>x.Key)),"Recovery copy is incomplete");
        Assert(await PluginInstaller.RemoveManagedAsync(box.InstallSelection) == 0, "Not idempotent");
        box.AssertUnrelated();
    }

    private static async Task RemoveNoModsAsync()
    {
        using var box = new Sandbox(createManualPlugin:false);
        Assert(await PluginInstaller.RemoveManagedAsync(box.InstallSelection) == 0, "Unexpected removal");
        Assert(!Directory.Exists(Path.Combine(box.Game,"Mods")), "Created Mods during no-op removal");
        box.AssertUnrelated();
    }

    private static async Task PreserveOldReceiptAsync()
    {
        using var box = new Sandbox();
        await InstallFixture(box);
        File.WriteAllText(box.Destination(".blackraven-plugin-install.json"), JsonSerializer.Serialize(new { schemaVersion = 1, id = Id, version = VersionOne }));
        var original=SnapshotPlugin(box);
        Assert(await PluginInstaller.RemoveManagedAsync(box.InstallSelection) == 0, "Removed unitemized install");
        Assert(original.OrderBy(x=>x.Key).SequenceEqual(SnapshotPlugin(box).OrderBy(x=>x.Key)), "Unitemized files changed");
        box.AssertUnrelated();
    }

    private static async Task RefuseChangedReceiptFilesAsync()
    {
        foreach (var alteration in new[]{"edit","extra","missing","directory","receipt"})
        {
            using var box = new Sandbox();
            await InstallFixture(box);
            if (alteration=="edit")
            {
                var old=File.ReadAllBytes(box.Destination(Pak));
                old[0]^=1; File.WriteAllBytes(box.Destination(Pak),old);
            }
            if (alteration=="extra") File.WriteAllText(box.Destination("user.ini"),"my data");
            if (alteration=="missing") File.Delete(box.Destination(Sig));
            if (alteration=="directory") Directory.CreateDirectory(box.Destination("MyEmptyFolder"));
            if (alteration=="receipt") File.WriteAllText(box.Destination(".blackraven-plugin-install.json"),"{\"schemaVersion\":99}");
            var before=SnapshotPlugin(box);
            await ExpectRejectionAsync(()=>PluginInstaller.RemoveManagedAsync(box.InstallSelection),alteration);
            Assert(before.OrderBy(x=>x.Key).SequenceEqual(SnapshotPlugin(box).OrderBy(x=>x.Key)), "Rejected tree changed: "+alteration);
            if(alteration=="directory") Assert(Directory.Exists(box.Destination("MyEmptyFolder")),"Extra folder removed");
            box.AssertUnrelated();
        }
    }

    private static async Task RestoreRemovalFaultAsync()
    {
        using var box = new Sandbox();
        await InstallFixture(box);
        var before=SnapshotPlugin(box); bool reached=false;
        try
        {
            PluginInstaller.AfterRemovalMoveForTests=()=>
            {
                reached=!Directory.Exists(box.Target);
                throw new IOException("fixture removal commit fault");
            };
            await ExpectRejectionAsync(()=>PluginInstaller.RemoveManagedAsync(box.InstallSelection),"removal fault");
        }
        finally { PluginInstaller.AfterRemovalMoveForTests=null; }
        Assert(reached && before.OrderBy(x=>x.Key).SequenceEqual(SnapshotPlugin(box).OrderBy(x=>x.Key)),"Failed removal was not rolled back");
        box.AssertUnrelated();
    }

    private static async Task RefuseOccupiedLockAsync()
    {
        using var box = new Sandbox(); await InstallFixture(box);
        using var lockStream = new FileStream(Path.Combine(box.Game,".blackraven-plugin-install.lock"), FileMode.Open,FileAccess.ReadWrite,FileShare.None);
        var before=SnapshotPlugin(box);
        await ExpectRejectionAsync(()=>PluginInstaller.RemoveManagedAsync(box.InstallSelection),"another launcher owns the install lock");
        Assert(before.OrderBy(x=>x.Key).SequenceEqual(SnapshotPlugin(box).OrderBy(x=>x.Key)),"Changed locked install");
        box.AssertUnrelated();
    }

    private static async Task RefuseRemovalCancelledAsync()
    {
        using var box = new Sandbox(); await InstallFixture(box);
        using var cancel = new CancellationTokenSource();
        var before=SnapshotPlugin(box);
        try
        {
            PluginInstaller.AfterRemovalMoveForTests=()=>cancel.Cancel();
            await PluginInstaller.RemoveManagedAsync(box.InstallSelection,cancel.Token);
            throw new InvalidOperationException("Removal continued after cancellation");
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested) { }
        finally { PluginInstaller.AfterRemovalMoveForTests=null; }
        Assert(before.OrderBy(x=>x.Key).SequenceEqual(SnapshotPlugin(box).OrderBy(x=>x.Key)),"Cancelled removal lost data");
        box.AssertUnrelated();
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

    private static Task PrepareModsWithEmptyCatalogAsync()
    {
        using var box = new Sandbox(createManualPlugin: false);
        var expected = Path.Combine(box.Game, "Mods");
        Assert(!Directory.Exists(expected), "Sandbox unexpectedly contains Mods before preparing it");
        Assert(PluginInstaller.ValidateCatalog("{\"schemaVersion\":1,\"plugins\":[]}").Count == 0,
            "Approved empty catalog was rejected");
        var first = PluginInstaller.EnsureModsDirectory(box.InstallSelection);
        var repeated = PluginInstaller.EnsureModsDirectory(box.InstallSelection);
        Assert(first == expected && repeated == expected && Directory.Exists(expected), "Unexpected Mods path");
        Assert(!Directory.EnumerateFileSystemEntries(expected).Any(), "An empty catalog created unexpected plugin files");
        box.AssertUnrelated();
        return Task.CompletedTask;
    }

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

    private static async Task AcceptRegistryOnlyAsync()
    {
        var data = Fixture(VersionOne).Where(x => x.Path.EndsWith(".uplugin", StringComparison.Ordinal) || x.Path == Pak)
            .Append(new Payload("AssetRegistry.bin", new byte[] { 0, 1, 2, 0xFE, 0xFF })).ToArray();
        using var box = new Sandbox();
        using var client = PluginInstaller.CreateTestHttpClient(new FakeHttp(data));
        await Install(box, Package(data), client);
        foreach (var item in data)
            Assert(File.ReadAllBytes(box.Destination(item.Path)).SequenceEqual(item.Bytes), "Registry-only payload was changed");
        Assert(!File.Exists(box.Destination("Config/Game.ini")), "Unexpected synthetic Game.ini");
        RejectCatalog(data.Select(x => x.Path == "AssetRegistry.bin" ? x with { Path = "Config/AssetRegistry.bin" } : x).ToArray(), "nested registry");
        RejectCatalog(data.Append(new Payload("Other.bin", Text("unknown binary"))).ToArray(), "unknown root binary");
        RejectCatalog(data.Where(x => x.Path != "AssetRegistry.bin").Append(new Payload("Config/Engine.ini", Text("missing registry and Game.ini"))).ToArray(), "missing required metadata");
        box.AssertUnrelated();
    }

    private static async Task AcceptGitHubMediaAsync()
    {
        using var box = new Sandbox();
        var files = Fixture(VersionOne).Where(x => x.Path != Sig).ToArray();
        var package = Package(files);
        var mediaUrl = "https://media.githubusercontent.com/media/vitalyar300-dot/BlackRaven-Mods/main/files/plugins/" + Id + "/" + Pak;
        var changed = package with
        {
            Files = package.Files.Select(file => file.Path == Pak ? file with { Url = mediaUrl } : file).ToArray()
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
        using var client = PluginInstaller.CreateTestHttpClient(new FakeHttp(files, substituteMedia: true));
        await Install(box, parsed, client);
        Assert(File.Exists(box.Destination(Pak)), "LFS PAK not installed");
        box.AssertUnrelated();
    }

    private static async Task ExcludeOutfitPluginAsync()
    {
        var files = Fixture(VersionOne).Where(x => x.Path != Sig).ToArray();
        var ordinary = Package(files);
        var outfit = new PluginPackage("pacodezda", VersionOne,
            ordinary.Files.Select(f => f with
            {
                Path = f.Path.Replace(Id, "pacodezda", StringComparison.Ordinal),
                Url = f.Url.Replace(Id, "pacodezda", StringComparison.Ordinal)
            }).ToArray());
        var catalog = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            plugins = new[] { ordinary, outfit }.Select(p => new
            {
                id = p.Id, version = p.Version,
                files = p.Files.Select(f => new { path = f.Path, url = f.Url, sha256 = f.Sha256, size = f.Size })
            })
        });
        var accepted = PluginInstaller.ValidateCatalog(catalog);
        Assert(accepted.Count == 1 && accepted[0].Id == Id, "Outfit plugin was exposed in catalog");
        using var box = new Sandbox();
        using var client = PluginInstaller.CreateTestHttpClient(new FakeHttp(files));
        await ExpectRejectionAsync(
            () => PluginInstaller.InstallAsync(box.InstallSelection, outfit, client, null, CancellationToken.None),
            "excluded plugin direct install");
        Assert(!Directory.Exists(Path.Combine(box.Game, "Mods", "pacodezda")), "Excluded plugin folder created");
    }

    private static async Task AcceptPinnedCommitCatalogAsync()
    {
        const string sha = "dc1259e79f9b9db827c8dcd9b793081b47a628f3";
        var files = Fixture(VersionOne).Where(x => x.Path != Sig).ToArray();
        var catalogUrl = "https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/main/plugin-catalog.json";
        var catalog = Catalog(files).Replace("/main/files/plugins/", "/" + sha + "/files/plugins/");
        catalog = catalog.Replace("https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/" + sha + "/files/plugins/" + Id + "/" + Pak,
            "https://media.githubusercontent.com/media/vitalyar300-dot/BlackRaven-Mods/" + sha + "/files/plugins/" + Id + "/" + Pak);
        using var http = PluginInstaller.CreateTestHttpClient(new CatalogHttp(catalogUrl, catalog));
        var packages = await PluginInstaller.DownloadCatalogAsync(http, catalogUrl, CancellationToken.None);
        Assert(packages.Count == 1 && packages[0].Files.Count == 4, "Pinned catalog was not loaded");
    }

    private static async Task RejectUntrustedCatalogRefAsync()
    {
        const string sha = "dc1259e79f9b9db827c8dcd9b793081b47a628f3";
        var files = Fixture(VersionOne).Where(x => x.Path != Sig).ToArray();
        var catalogUrl = "https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/main/plugin-catalog.json";
        var mutableCatalog = Catalog(files).Replace("/main/files/plugins/", "/experimental/files/plugins/");
        using (var http = PluginInstaller.CreateTestHttpClient(new CatalogHttp(catalogUrl, mutableCatalog)))
            await ExpectRejectionAsync(async () => { await PluginInstaller.DownloadCatalogAsync(http, catalogUrl, CancellationToken.None); }, "untrusted branch ref");

        var mixedCatalog = Catalog(files).Replace("/main/files/plugins/", "/" + sha + "/files/plugins/")
            .Replace("/" + sha + "/files/plugins/" + Id + "/Config/Game.ini", "/main/files/plugins/" + Id + "/Config/Game.ini");
        using (var http = PluginInstaller.CreateTestHttpClient(new CatalogHttp(catalogUrl, mixedCatalog)))
            await ExpectRejectionAsync(async () => { await PluginInstaller.DownloadCatalogAsync(http, catalogUrl, CancellationToken.None); }, "mixed plugin revisions");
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

    private static async Task SkipCurrentPluginAsync()
    {
        using var box = new Sandbox();
        var data = Fixture(VersionOne);
        using var first = PluginInstaller.CreateTestHttpClient(new FakeHttp(data));
        var installed = await PluginInstaller.InstallAsync(box.InstallSelection, Package(data), first, null, default);
        Assert(installed == PluginSyncResult.Installed, "Initial result should be installed");
        var before = SnapshotPlugin(box);
        using var fake = new FakeHttp(Array.Empty<Payload>());
        using var client = PluginInstaller.CreateTestHttpClient(fake);
        var result = await PluginInstaller.InstallAsync(box.InstallSelection, Package(data), client, null, default);
        Assert(result == PluginSyncResult.Current && fake.Requested.IsEmpty, "Current plugin was downloaded again");
        Assert(before.OrderBy(x => x.Key).SequenceEqual(SnapshotPlugin(box).OrderBy(x => x.Key)), "Current tree was changed");
        box.AssertUnrelated();
    }

    private static async Task UpdateChangedPluginAsync()
    {
        using var box = new Sandbox();
        var initial = Fixture(VersionOne);
        using (var first = PluginInstaller.CreateTestHttpClient(new FakeHttp(initial)))
            await Install(box, Package(initial), first);
        var next = Fixture(VersionTwo).Where(f => f.Path != Sig).ToArray();
        using var fake = new FakeHttp(next.Where(f => f.Path == Pak || f.Path.EndsWith(".uplugin")));
        using var client = PluginInstaller.CreateTestHttpClient(fake);
        var result = await PluginInstaller.InstallAsync(box.InstallSelection, Package(next, VersionTwo), client, null, default);
        Assert(result == PluginSyncResult.Updated, "Expected updated result");
        Assert(fake.Requested.Count == 2 && fake.Requested.Contains(Url(Pak)) &&
            fake.Requested.Contains(Url(Id + ".uplugin")), "Unexpected network requests");
        foreach (var item in next)
            Assert(File.ReadAllBytes(box.Destination(item.Path)).SequenceEqual(item.Bytes), "Updated file mismatch");
        Assert(!File.Exists(box.Destination(Sig)), "Obsolete file remains in old plugin");
        box.AssertUnrelated();
    }

    private static async Task UpdateChangedPaksAsync()
    {
        using var box = new Sandbox();
        const string prefix = "https://media.githubusercontent.com/media/vitalyar300-dot/BlackRaven-Mods/main/files/blackraven-pve-client/";
        const string manifest = "https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/main/manifest.json";
        var files = new[] { new Payload("current.pak", Text("current")), new Payload("old.pak", Text("new bytes")), new Payload("missing.pak", Text("new file")) };
        var target = Path.Combine(box.Game, "Content", "Paks", "~mods");
        File.WriteAllBytes(Path.Combine(target, files[0].Path), files[0].Bytes);
        File.WriteAllBytes(Path.Combine(target, files[1].Path), Text("old bytes"));
        var catalog = JsonSerializer.Serialize(new { schemaVersion = 1, mods = new[] { new {
            id = "blackraven-pve-client", files = files.Select(f => new {
                name = f.Path, url = prefix + f.Path, sha256 = Convert.ToHexString(SHA256.HashData(f.Bytes)), size = f.Bytes.LongLength
            }) } } });
        using var handler = new PakFixtureHttp(new Dictionary<string, byte[]> {
            [manifest] = Text(catalog), [prefix + files[1].Path] = files[1].Bytes, [prefix + files[2].Path] = files[2].Bytes });
        using var client = new HttpClient(handler);
        var result = await PakInstaller.SyncAsync(box.InstallSelection, null, default, client);
        Assert(result.Installed == 1 && result.Updated == 1 && result.Current == 1, "Incorrect PAK sync counts");
        Assert(handler.Requested.Count == 3 && !handler.Requested.Contains(prefix + files[0].Path), "Current PAK was fetched");
        foreach (var f in files) Assert(File.ReadAllBytes(Path.Combine(target, f.Path)).SequenceEqual(f.Bytes), "Incorrect PAK bytes");
        box.AssertUnrelated();
    }

    private sealed class PakFixtureHttp(Dictionary<string, byte[]> responses) : HttpMessageHandler
    {
        internal List<string> Requested { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var url = request.RequestUri!.AbsoluteUri;
            Requested.Add(url);
            if (!responses.TryGetValue(url, out var bytes)) throw new HttpRequestException("Unexpected PAK request: " + url);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                RequestMessage = request, Content = new ByteArrayContent(bytes) });
        }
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

    private static async Task AdoptMatchingManualAsync()
    {
        using var box = new Sandbox();
        var data = Fixture(VersionOne);
        foreach (var file in data)
        {
            var destination = box.Destination(file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllBytes(destination, file.Bytes);
        }
        using var fake = new FakeHttp(data);
        using var client = PluginInstaller.CreateTestHttpClient(fake);
        await Install(box, Package(data), client);
        Assert(File.Exists(box.Destination(".blackraven-plugin-install.json")), "Missing adoption receipt");
        foreach (var file in data)
            Assert(File.ReadAllBytes(box.Destination(file.Path)).SequenceEqual(file.Bytes), "Manual file modified on adoption");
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

    private sealed class CatalogHttp(string url, string catalog) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert(request.RequestUri?.AbsoluteUri == url, "Unexpected catalog request");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(catalog))
            });
        }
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

        internal Sandbox(bool createGameSentinel = true, bool createManualPlugin = true)
        {
            InstallSelection = Path.Combine(_root, "SteamLibrary", "steamapps", "common", "SCUM");
            Game = Path.Combine(InstallSelection, "SCUM");
            if (createGameSentinel)
                Sentinel("Binaries/Win64/SCUM.exe", "Plain text marker; do not run.");
            Sentinel("Content/Paks/stock-marker.pak", "stock sentinel");
            Sentinel("Content/Paks/~mods/legacy-marker.pak", "legacy sentinel");
            Sentinel($"Content/Paks/~mods/{Id}.pak", "same-stem legacy sentinel");
            if (createManualPlugin) Sentinel("Mods/ManualPlugin/Config/Game.ini", "unrelated plugin sentinel");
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
