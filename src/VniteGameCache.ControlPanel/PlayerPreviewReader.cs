using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Indexing;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed record PreviewGame(string Id, string VniteId, string Title, string Cache, string RelativeExe,
    string CacheStatus, long Mb, string Policy, string Pin, string Mode, string MTool, string Played, bool Dark);

internal sealed record PreviewResult(string Summary, Bitmap Image);

internal sealed class PlayerPreviewReader(PlayerPreviewFiles files)
{
    private static string Digest(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    private static JsonDocument ReadJson(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length > 1024 * 1024) throw new IOException();
        return JsonDocument.Parse(input);
    }

    private SqliteConnectionFactory? Database()
    {
        var db = Environment.GetEnvironmentVariable("VGC_DB_PATH");
        if (string.IsNullOrWhiteSpace(db))
        {
            var settings = Environment.GetEnvironmentVariable("VGC_SETTINGS_PATH");
            if (string.IsNullOrWhiteSpace(settings)) settings = VgcPaths.SettingsPath;
            if (files.Check(settings))
            {
                using var json = ReadJson(settings);
                if (json.RootElement.TryGetProperty("database_path", out var configured)) db = configured.GetString();
            }
            if (string.IsNullOrWhiteSpace(db)) db = VgcPaths.DatabasePath;
        }
        if (!files.Check(db) || new[] { "-wal", "-shm", "-journal" }.Any(s => !files.Check(db + s, allowMissing: true)))
            return null;
        return new SqliteConnectionFactory(new DatabaseOptions(db, BusyTimeoutMilliseconds: 100, ReadOnly: true));
    }

    private string Route(string id)
    {
        if (!ThinShellRouting.TryNormalizeVniteId(id, out var key)) return id.Length == 0 ? "独立" : "未知";
        if (files.Check(ThinShellRouting.ThinLauncherPath(VgcPaths.DataRoot, key))) return "v2 薄壳";
        if (files.Check(ThinShellRouting.V1WrapperPath(VgcPaths.DataRoot, key))) return "v1 独立副本";
        return "未见独立入口";
    }

    private string Patch(string id)
    {
        var root = Path.Combine(VgcPaths.DataRoot, "local-patches", Digest(id));
        if (files.Check(root, directory: true))
        {
            foreach (var folder in Directory.EnumerateDirectories(root, "bundle-*").Take(8))
            {
                var path = Path.Combine(folder, "manifest.json");
                if (!files.Check(path)) continue;
                using var doc = ReadJson(path);
                var item = doc.RootElement;
                if (item.TryGetProperty("GameId", out var game) && game.GetString() == id &&
                    item.TryGetProperty("Purpose", out var purpose) && purpose.GetString() == "bundle-")
                    return "发现同游戏补丁归档，版本与完整性未核验";
            }
        }
        return "限量检查未发现同游戏补丁";
    }

    private string Timeline(List<string> profiles, Dictionary<string, List<string>> backups, CancellationToken token)
    {
        if (profiles.Count > 16) return "存档配置超过 16 个，未统计时间线";
        int count = 0, pinned = 0;
        foreach (var profile in profiles)
        {
            token.ThrowIfCancellationRequested();
            var names = backups.GetValueOrDefault(profile) ?? [];
            var root = SaveRadar.SnapshotRoot(profile);
            if (files.Check(root, directory: true))
            {
                foreach (var path in Directory.EnumerateFiles(root, "auto-*.zip").Take(201))
                {
                    var name = Path.GetFileName(path);
                    if (SaveRadar.IsOwnedSnapshot(name) && files.Check(path)) names.Add(name);
                }
                var meta = SaveRadar.TimelineMetaPath(profile);
                if (files.Check(meta))
                {
                    using var doc = ReadJson(meta);
                    if (doc.RootElement.GetProperty("schema_version").GetInt32() != 1) throw new IOException();
                    var entries = doc.RootElement.GetProperty("entries");
                    pinned += names.Count(name => entries.TryGetProperty(name, out var entry) &&
                        entry.GetProperty("pinned").GetBoolean());
                }
            }
            count += names.Count;
        }
        return $"存档配置 {profiles.Count} · 时间线快照 {count} · 固定 {pinned}（限量统计，含备份记录）";
    }

    private static string Short(string? text) => string.IsNullOrWhiteSpace(text) ? "暂无" :
        text.ReplaceLineEndings(" ") is { Length: > 68 } line ? line[..67] + "…" : text.ReplaceLineEndings(" ");

    private static string TryRead(Func<string> read, string fallback)
    {
        try { return read(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException
            or InvalidOperationException or ArgumentException or PersistenceException or Microsoft.Data.Sqlite.SqliteException)
        { return fallback; }
    }

    internal PreviewResult Load(PreviewGame game, CancellationToken token)
    {
        string engine = "未知", entry = "未知", receipt = "未知";
        var timeline = TryRead(() =>
        {
            var factory = Database();
            if (factory == null) return "存档统计不可用";
            using var connection = factory.OpenConnection();
            using var query = connection.CreateCommand();
            query.Parameters.AddWithValue("$id", game.Id);
            query.CommandText = """
                SELECT relative_path FROM file_entries WHERE game_id=$id LIMIT 2048;
                SELECT save_profile_id FROM save_profiles WHERE game_id=$id LIMIT 17;
                SELECT save_profile_id, backup_path FROM save_backups WHERE game_id=$id LIMIT 200;
                """;
            var paths = new List<string>();
            var profiles = new List<string>();
            var backups = new Dictionary<string, List<string>>();
            using (var rows = query.ExecuteReader())
            {
                while (rows.Read()) paths.Add(rows.GetString(0));
                engine = EngineFingerprint.Detect(paths).PrimaryEngine;
                rows.NextResult();
                while (rows.Read()) profiles.Add(rows.GetString(0));
                rows.NextResult();
                while (rows.Read())
                {
                    var key = rows.GetString(0);
                    if (!backups.TryGetValue(key, out var list)) backups[key] = list = [];
                    list.Add(Path.GetFileName(rows.GetString(1)));
                }
            }
            token.ThrowIfCancellationRequested();
            var history = new LaunchHistoryRepository(factory);
            entry = history.LastSuccess(game.Id) is { } last ? Short(last.Recipe.RelativePath) + $" ({last.Mode})" : "暂无";
            receipt = Short(history.Latest(game.Id)?.Line);
            return Timeline(profiles, backups, token);
        }, "存档统计不可用");
        token.ThrowIfCancellationRequested();
        var route = TryRead(() => Route(game.VniteId), "未知");
        var patch = TryRead(() => Patch(game.Id), "补丁归档未核验");
        var pin = string.IsNullOrWhiteSpace(game.Pin) ? "未固定" : game.Pin;
        var policy = game.Policy.Contains("纯本地") ? "离线 · " + game.Policy : game.Policy;
        var summary = $"""
            {Short(game.Title)}
            【{game.CacheStatus}】【{engine} · 参考】【{route}】【{game.MTool}】【{pin}】【{policy}】
            最近成功入口  {entry}    游玩  {Short(game.Played)}
            短回执  {receipt}
            缓存  {game.Mb:N0} MB（记录值） · 路由  {route} · {game.Mode}
            {timeline}
            {patch}
            """;
        token.ThrowIfCancellationRequested();
        return new(summary, files.Artwork(VgcPaths.CoversRoot, game.VniteId, game.Id, game.Cache, game.RelativeExe)
            ?? Placeholder(game.Title, engine, game.Dark));
    }

    internal static Bitmap Placeholder(string title, string engine, bool dark)
    {
        var bitmap = new Bitmap(116, 156);
        try
        {
            using var canvas = Graphics.FromImage(bitmap);
            canvas.Clear(dark ? Color.FromArgb(38, 52, 66) : Color.FromArgb(228, 238, 248));
            using var brush = new SolidBrush(dark ? Color.AliceBlue : Color.MidnightBlue);
            using var font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 32);
            using var center = new StringFormat { Alignment = StringAlignment.Center };
            canvas.DrawString(string.IsNullOrWhiteSpace(title) ? "?" : StringInfo.GetNextTextElement(title.Trim()),
                font, brush, 58, 40, center);
            canvas.DrawString(engine.Replace("RPG Maker", "RPG"), SystemFonts.MessageBoxFont, brush, 58, 112, center);
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }
}
