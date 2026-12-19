using Microsoft.Extensions.Logging.Abstractions;
using Starward.Platforms;
using Starward.Platforms.DailyNote;
using Starward.Platforms.GameRecord;
using Starward.Platforms.Install;

int passed = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    passed++;
}

var games = new PlatformRegistry([]);
foreach (var (alias, expected) in new[]
{
    (" WUWA ", PlatformIds.WuwaCN), ("wuwa_global", PlatformIds.WuwaGlobal),
    ("arknights", PlatformIds.ArknightsCN), ("endfield", PlatformIds.EndfieldCN),
    ("endfield_global", PlatformIds.EndfieldGlobal), ("nte", PlatformIds.NevernessCN),
    ("silverpalace", PlatformIds.SilverPalaceCN), ("azurpromilia", PlatformIds.AzurPromiliaCN)
})
{
    foreach (string key in new[] { alias, expected.Id, expected.GameBiz.Value })
        Check(games.TryResolveGameId(key)?.Id == expected.Id, $"Route {key}");
}
Check(games.TryResolveGameId(" custom_Test ")?.Id == "custom_Test", "Custom ID casing");
Check(games.TryResolveGameId(null) is null, "Null identifier");
Check(games.TryResolveGameId("hk4e_cn") is null, "Native game stays native");

using var http = new HttpClient();
var notes = new PlatformDailyNoteRegistry([
    new KuroDailyNoteProvider(NullLogger<KuroDailyNoteProvider>.Instance, http),
    new SklandDailyNoteProvider(NullLogger<SklandDailyNoteProvider>.Instance, http)]);
var records = new PlatformGameRecordRegistry([
    new KuroGameRecordProvider(NullLogger<KuroGameRecordProvider>.Instance, http),
    new SklandGameRecordProvider(NullLogger<SklandGameRecordProvider>.Instance, http)]);
foreach (var game in new[] { PlatformIds.WuwaCN, PlatformIds.ArknightsCN,
    PlatformIds.EndfieldCN, PlatformIds.EndfieldGlobal })
{
    var biz = game.GameBiz;
    string? key = notes.GetProvider(biz)?.GetLoginAccount(biz).PublisherKey;
    Check(!string.IsNullOrWhiteSpace(key) &&
        key == records.GetProvider(biz)?.GetLoginAccount(biz).PublisherKey, $"Account sharing {biz}");
}
Check(notes.GetProvider(PlatformIds.EndfieldCN.GameBiz)!.GetLoginAccount(PlatformIds.EndfieldCN.GameBiz).PublisherKey
    != notes.GetProvider(PlatformIds.EndfieldGlobal.GameBiz)!.GetLoginAccount(PlatformIds.EndfieldGlobal.GameBiz).PublisherKey,
    "Endfield CN and global credentials must stay separate");
Check(!notes.Supports("hk4e_cn") && !records.Supports("hk4e_cn"), "Native account isolation");
var sandbox = Directory.CreateTempSubdirectory("starward-install-");
try
{
    var root = sandbox.FullName;
    var runner = new PlatformInstallRunner(http, NullLogger<PlatformInstallRunner>.Instance);
    using var cleanup = (object)runner as IDisposable;
    Check(PlatformInstallRunner.ReadVersionMarker(root) is null, "Empty install");
    await File.WriteAllTextAsync(Path.Combine(root, PlatformInstallRunner.VersionMarkerFile), "{");
    Check(PlatformInstallRunner.ReadVersionMarker(root) is null, "Corrupt marker");
    await PlatformInstallRunner.WritePredownloadMarkerAsync(root, PlatformIds.WuwaCN.Id, "1.2.3", root);
    Check(PlatformInstallRunner.ReadPredownloadVersionMarker(root) == new Version(1, 2, 3), "Predownload marker");

    // A valid local file must never require the intentionally unusable download URL.
    var target = Path.Combine(root, "asset.dat");
    await File.WriteAllTextAsync(target, "abc");
    var item = new PlatformDownloadItem("asset.dat", "", [], 3, "900150983cd24fb0d6963f7d28e17f72");
    var plan = new PlatformInstallPlan(PlatformIds.WuwaCN, "Offline", "1.2.3", PlatformInstallMode.FileManifest, [item]);
    await runner.ExecuteAsync(plan, root, forceFullMd5Verify: true);
    Check(PlatformInstallRunner.ReadVersionMarker(root) == new Version(1, 2, 3), "Installed version");
    Check(PlatformInstallRunner.ReadPredownloadVersionMarker(root) is null, "Completed predownload cleared");
    Check(File.Exists(Path.Combine(root, PlatformInstallRunner.ManifestCacheFile)), "Manifest persisted");
    await runner.ExecuteAsync(plan, root);
    Check(await File.ReadAllTextAsync(target) == "abc", "Incremental run preserves verified file");
    string stage = Path.Combine(root, ".starward_predownload", "1.2.3");
    Directory.CreateDirectory(stage);
    string unrelated = Path.Combine(stage, "keep.dat");
    await File.WriteAllTextAsync(unrelated, "keep");
    await runner.ExecuteAsync(plan, root);
    Check(File.Exists(unrelated), "Cleanup preserves unrelated staging files");
    try
    {
        await runner.ExecuteAsync(plan with { IsPredownload = true, TargetVersion = ".." }, root);
        throw new InvalidOperationException("Invalid staging directory accepted");
    }
    catch (InvalidDataException) { Check(true, "Invalid staging directory rejected"); }
}
finally
{
    sandbox.Delete(recursive: true);
}
Console.WriteLine($"{passed} Plus regression checks passed.");
