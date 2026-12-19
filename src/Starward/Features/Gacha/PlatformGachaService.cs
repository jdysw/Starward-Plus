using Dapper;
using Microsoft.Extensions.Logging;
using MiniExcelLibs;
using Starward.Core;
using Starward.Core.Gacha;
using Starward.Features.Database;
using Starward.Helpers;
using Starward.Platforms.Gacha;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.Gacha;

internal sealed class PlatformGachaService : GachaLogService
{
    private static bool _tableInitialized;
    private static readonly Lock _tableLock = new();

    private readonly GameBiz _gameBiz;
    private readonly IPlatformGachaProvider _provider;
    private readonly Dictionary<int, PlatformGachaType> _poolMap;

    public PlatformGachaService(GameBiz gameBiz, IPlatformGachaProvider provider)
        : base(AppConfig.GetLogger<GachaLogService>(), new PlatformNoOpGachaLogClient(provider))
    {
        _gameBiz = gameBiz;
        _provider = provider;
        _poolMap = provider.QueryGachaTypes.ToDictionary(x => x.Value);
        EnsureTableInitialized();
    }

    protected override GameBiz CurrentGameBiz => _gameBiz;

    protected override string GachaTableName => "PlatformGachaItem";

    public PlatformAccountDescriptor? OfficialLoginAccount => _provider.GetOfficialLoginAccount(_gameBiz);

    private static void EnsureTableInitialized()
    {
        if (_tableInitialized)
        {
            return;
        }
        lock (_tableLock)
        {
            if (_tableInitialized)
            {
                return;
            }
            using var dapper = DatabaseService.CreateConnection();
            dapper.Execute("""
                CREATE TABLE IF NOT EXISTS PlatformGachaItem
                (
                    GameKey   TEXT    NOT NULL,
                    Uid       INTEGER NOT NULL,
                    Id        INTEGER NOT NULL,
                    Name      TEXT,
                    Time      TEXT    NOT NULL,
                    ItemId    INTEGER NOT NULL,
                    ItemType  TEXT,
                    RankType  INTEGER NOT NULL,
                    GachaType INTEGER NOT NULL,
                    Count     INTEGER NOT NULL,
                    Lang      TEXT,
                    PRIMARY KEY (GameKey, Uid, Id)
                );
                CREATE INDEX IF NOT EXISTS IX_PlatformGachaItem_GameKey_Uid_GachaType ON PlatformGachaItem (GameKey, Uid, GachaType);
                CREATE INDEX IF NOT EXISTS IX_PlatformGachaItem_GameKey_Uid_Time ON PlatformGachaItem (GameKey, Uid, Time);
                """);
            _tableInitialized = true;
        }
    }

    protected override List<GachaLogItemEx> GetGachaLogItemsByQueryType(IEnumerable<GachaLogItemEx> items, IGachaType type)
    {
        return items.Where(x => x.GachaType == type.Value).ToList();
    }

    public override List<long> GetUids()
    {
        using var dapper = DatabaseService.CreateConnection();
        return dapper.Query<long>(
            "SELECT DISTINCT Uid FROM PlatformGachaItem WHERE GameKey = @GameKey ORDER BY Uid;",
            new { _provider.GameKey }).ToList();
    }

    public override List<GachaLogItemEx> GetGachaLogItemEx(long uid)
    {
        using var dapper = DatabaseService.CreateConnection();
        var list = dapper.Query<GachaLogItemEx>("""
            SELECT Uid, Id, Name, Time, ItemId, ItemType, RankType, GachaType, Count, Lang
            FROM PlatformGachaItem
            WHERE GameKey = @GameKey AND Uid = @uid
            ORDER BY Id;
            """, new { _provider.GameKey, uid }).ToList();

        foreach (var type in _provider.QueryGachaTypes)
        {
            var poolItems = GetGachaLogItemsByQueryType(list, type);
            int index = 0;
            int pity = 0;
            foreach (var item in poolItems)
            {
                item.Index = ++index;
                item.Pity = ++pity;
                item.SoftPity = type.SoftPity;
                item.HardPity = type.HardPity;
                if (item.RankType == 5)
                {
                    pity = 0;
                }
            }
        }
        return list;
    }

    public override (List<GachaTypeStats> GachaStats, List<GachaLogItemEx> ItemStats) GetGachaTypeStats(long uid)
    {
        var (statsList, itemStats) = base.GetGachaTypeStats(uid);
        foreach (var stats in statsList)
        {
            if (_poolMap.TryGetValue(stats.GachaType, out var pool))
            {
                foreach (var item in stats.List_5)
                {
                    item.SoftPity = pool.SoftPity;
                    item.HardPity = pool.HardPity;
                }
                foreach (var item in stats.List_4)
                {
                    item.SoftPity = pool.SoftPity;
                    item.HardPity = pool.HardPity;
                }
            }
        }
        return (statsList, itemStats);
    }

    public override string? GetGachaLogUrlFromWebCache(GameBiz gameBiz, string path)
    {
        string? url = _provider.ExtractGachaUrlFromInstallPath(gameBiz, path);
        if (!string.IsNullOrWhiteSpace(url))
        {
            return url;
        }
        var account = OfficialLoginAccount;
        return account is not null ? PlatformAccountStore.GetToken(account.PublisherKey) : null;
    }

    public override async Task<long> GetUidFromGachaLogUrl(string url)
    {
        long uid = await _provider.ResolveUidAsync(url);
        // The sync input can also be an account token or an entire JSON export.
        // Only web links belong in the URL cache exposed by "Copy URL".
        if (uid > 0 && IsWebLink(url))
        {
            using var dapper = DatabaseService.CreateConnection();
            dapper.Execute(
                "INSERT OR REPLACE INTO GachaLogUrl (GameBiz, Uid, Url, Time) VALUES (@GameBiz, @Uid, @Url, @Time);",
                new GachaLogUrl(CurrentGameBiz, uid, url));
        }
        return uid;
    }

    private static bool IsWebLink(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0;

    public override string? GetGachaLogUrlByUid(long uid)
    {
        var url = base.GetGachaLogUrlByUid(uid);
        return IsWebLink(url) ? url : null;
    }

    public override async Task<long> GetGachaLogAsync(string url, bool all, string? lang = null, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        using var dapper = DatabaseService.CreateConnection();
        progress?.Report(Lang.GachaLogService_GettingUid);
        long uid = await _provider.ResolveUidAsync(url, cancellationToken);
        if (uid <= 0)
        {
            progress?.Report(Lang.GachaLogService_ThisAccountHasNoGachaRecordsInTheLast6Months);
            return 0;
        }

        long existingMaxId = 0;
        if (!all)
        {
            existingMaxId = dapper.QueryFirstOrDefault<long>(
                "SELECT Id FROM PlatformGachaItem WHERE GameKey = @GameKey AND Uid = @Uid ORDER BY Id DESC LIMIT 1;",
                new { _provider.GameKey, Uid = uid });
        }

        var internalProgress = new Progress<(IGachaType GachaType, int Page)>(x =>
            progress?.Report(string.Format(Lang.GachaLogService_GetGachaProgressText, x.GachaType.ToLocalization(), x.Page)));

        List<GachaLogItem> list = await _provider.FetchGachaLogAsync(url, existingMaxId, all, lang, internalProgress, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        int oldCount = dapper.QueryFirstOrDefault<int>(
            "SELECT COUNT(*) FROM PlatformGachaItem WHERE GameKey = @GameKey AND Uid = @Uid;",
            new { _provider.GameKey, Uid = uid });

        InsertGachaLogItems(list);

        int newCount = dapper.QueryFirstOrDefault<int>(
            "SELECT COUNT(*) FROM PlatformGachaItem WHERE GameKey = @GameKey AND Uid = @Uid;",
            new { _provider.GameKey, Uid = uid });

        progress?.Report(string.Format(Lang.GachaLogService_GetGachaResult, list.Count, Math.Max(0, newCount - oldCount)));
        return uid;
    }

    protected override int InsertGachaLogItems(List<GachaLogItem> items)
    {
        if (items.Count == 0)
        {
            return 0;
        }
        using var dapper = DatabaseService.CreateConnection();
        using var t = dapper.BeginTransaction();
        var rows = items.Select(x => new
        {
            _provider.GameKey,
            x.Uid,
            x.Id,
            x.Name,
            x.Time,
            x.ItemId,
            x.ItemType,
            x.RankType,
            x.GachaType,
            x.Count,
            x.Lang,
        });
        int affected = dapper.Execute("""
            INSERT OR REPLACE INTO PlatformGachaItem (GameKey, Uid, Id, Name, Time, ItemId, ItemType, RankType, GachaType, Count, Lang)
            VALUES (@GameKey, @Uid, @Id, @Name, @Time, @ItemId, @ItemType, @RankType, @GachaType, @Count, @Lang);
            """, rows, t);
        t.Commit();
        return affected;
    }

    public override int DeleteUid(long uid)
    {
        using var dapper = DatabaseService.CreateConnection();
        return dapper.Execute(
            "DELETE FROM PlatformGachaItem WHERE GameKey = @GameKey AND Uid = @uid;",
            new { _provider.GameKey, uid });
    }

    public override int DeleteGachaLogByTime(long uid, DateTime begin, DateTime end)
    {
        using var dapper = DatabaseService.CreateConnection();
        return dapper.Execute(
            "DELETE FROM PlatformGachaItem WHERE GameKey = @GameKey AND Uid = @uid AND Time >= @begin AND Time <= @end;",
            new { _provider.GameKey, uid, begin, end });
    }

    public override async Task ExportGachaLogAsync(long uid, string file, string format)
    {
        if (format is "excel")
        {
            var list = GetGachaLogItemEx(uid);
            var template = Path.Combine(AppContext.BaseDirectory, @"Assets\Template\GachaLog.xlsx");
            if (File.Exists(template))
            {
                await MiniExcel.SaveAsByTemplateAsync(file, template, new { list });
            }
            else
            {
                await MiniExcel.SaveAsAsync(file, list.Select(x => new
                {
                    UID = x.Uid.ToString(), ID = x.Id.ToString(), x.Time, x.Name,
                    x.ItemType, x.RankType, x.GachaType, x.Count, x.Lang
                }), overwriteFile: true);
            }
            return;
        }

        using var dapper = DatabaseService.CreateConnection();
        var items = dapper.Query<GachaLogItem>("""
            SELECT Uid, Id, Name, Time, ItemId, ItemType, RankType, GachaType, Count, Lang
            FROM PlatformGachaItem
            WHERE GameKey = @GameKey AND Uid = @uid
            ORDER BY Id;
            """, new { _provider.GameKey, uid }).ToList();

        DateTimeOffset now = DateTimeOffset.Now;
        var exportObj = new PlatformGachaExportFile
        {
            Info = new PlatformGachaExportInfo
            {
                GameKey = _provider.GameKey,
                Uid = uid,
                Lang = items.LastOrDefault()?.Lang ?? "",
                ExportTimestamp = now.ToUnixTimeSeconds(),
                ExportTime = now.ToString("yyyy-MM-dd HH:mm:ss"),
                ExportApp = "Starward",
                ExportAppVersion = AppConfig.AppVersion,
            },
            List = items,
        };

        using FileStream fs = File.Create(file);
        await JsonSerializer.SerializeAsync(fs, exportObj, AppConfig.JsonSerializerOptions);
    }

    public override long ImportGachaLog(string file)
    {
        string content = File.ReadAllText(file);
        var obj = JsonSerializer.Deserialize<PlatformGachaExportFile>(content);
        if (obj?.List is not null && obj.List.Count > 0)
        {
            long uid = ValidateImport(obj, _provider.GameKey);
            string lang = obj.Info?.Lang ?? "";
            foreach (var item in obj.List)
            {
                if (item.Uid == 0)
                {
                    item.Uid = uid;
                }
                if (string.IsNullOrWhiteSpace(item.Lang))
                {
                    item.Lang = lang;
                }
            }

            int count = InsertGachaLogItems(obj.List);
            InAppToast.MainWindow?.Success($"Uid {uid}", $"已导入 {count} 条{_provider.DisplayTitle}", 5000);
            return uid;
        }

        if (_provider.TryParseExternalImportJson(content, out long externalUid, out var externalItems) && externalItems.Count > 0)
        {
            int count = InsertGachaLogItems(externalItems);
            InAppToast.MainWindow?.Success($"Uid {externalUid}", $"已导入 {count} 条{_provider.DisplayTitle}", 5000);
            return externalUid;
        }

        return 0;
    }

    private static long ValidateImport(PlatformGachaExportFile obj, string gameKey)
    {
        if (!string.IsNullOrWhiteSpace(obj.Info?.GameKey) &&
            !string.Equals(obj.Info.GameKey, gameKey, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("抽卡记录所属游戏与当前游戏不一致。");
        long uid = obj.Info?.Uid ?? 0;
        if (uid == 0) uid = obj.List.Select(item => item.Uid).FirstOrDefault(value => value != 0);
        if (uid <= 0 || obj.List.Any(item => item.Uid != 0 && item.Uid != uid))
            throw new InvalidDataException("抽卡记录缺少有效 UID 或包含多个账号。");
        var ids = new HashSet<long>();
        if (obj.List.Any(item => item.Id == 0 || !ids.Add(item.Id)))
            throw new InvalidDataException("抽卡记录缺少记录 ID 或存在重复 ID。");
        return uid;
    }

    public override Task<string> UpdateGachaInfoAsync(GameBiz gameBiz, string lang, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(lang);
    }

    public override Task<(string Language, int Count)> ChangeGachaItemNameAsync(GameBiz gameBiz, string lang, CancellationToken cancellationToken = default)
    {
        return Task.FromResult((lang, 0));
    }

    private sealed class PlatformNoOpGachaLogClient : GachaLogClient
    {
        public override IReadOnlyCollection<IGachaType> QueryGachaTypes { get; init; }

        public PlatformNoOpGachaLogClient(IPlatformGachaProvider provider) : base(null)
        {
            QueryGachaTypes = provider.QueryGachaTypes.Cast<IGachaType>().ToList();
        }

        public override Task<IEnumerable<GachaLogItem>> GetGachaLogAsync(string gachaUrl, long endId = 0, string? lang = null, IProgress<(IGachaType GachaType, int Page)>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(Enumerable.Empty<GachaLogItem>());

        public override Task<IEnumerable<GachaLogItem>> GetGachaLogAsync(string gachaUrl, IGachaType gachaType, long endId = 0, string? lang = null, IProgress<(IGachaType GachaType, int Page)>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(Enumerable.Empty<GachaLogItem>());

        protected override string GetGachaUrlPrefix(string gachaUrl, string? lang = null)
            => gachaUrl;

        public override Task<IEnumerable<GachaLogItem>> GetGachaLogAsync(string gachaUrl, GachaLogQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(Enumerable.Empty<GachaLogItem>());
    }

    private sealed class PlatformGachaExportFile
    {
        [JsonPropertyName("info")]
        public PlatformGachaExportInfo? Info { get; set; }

        [JsonPropertyName("list")]
        public List<GachaLogItem> List { get; set; } = [];
    }

    private sealed class PlatformGachaExportInfo
    {
        [JsonPropertyName("game_key")]
        public string GameKey { get; set; } = "";

        [JsonPropertyName("uid")]
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
        public long Uid { get; set; }

        [JsonPropertyName("lang")]
        public string Lang { get; set; } = "";

        [JsonPropertyName("export_timestamp")]
        public long ExportTimestamp { get; set; }

        [JsonPropertyName("export_time")]
        public string ExportTime { get; set; } = "";

        [JsonPropertyName("export_app")]
        public string ExportApp { get; set; } = "Starward";

        [JsonPropertyName("export_app_version")]
        public string? ExportAppVersion { get; set; }
    }
}
