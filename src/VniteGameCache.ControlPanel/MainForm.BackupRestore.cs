using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private static string BackupDatabase(string databasePath, string reason)
    {
        if (!File.Exists(databasePath)) throw new FileNotFoundException("数据库不存在", databasePath);
        var backupRoot = Path.Combine(VgcSettingsStore.LocalAppDataRoot, "backups", "database");
        Directory.CreateDirectory(backupRoot);
        var timestamp = DateTimeOffset.Now.ToString("yyyyMMddHHmmss");
        var backupPath = Path.Combine(backupRoot, $"vnite-game-cache.{reason}.{timestamp}.db");
        SqliteMaintenance.BackupOnline(databasePath, backupPath, overwrite: false);
        return backupPath;
    }

    private static IReadOnlyList<QuarantineEntryRecord> ActiveQuarantineForGame(SqliteConnectionFactory factory, string gameId) =>
        new QuarantineRepository(factory).ListByGame(gameId)
            .Where(entry => entry.RestoredUtc is null && entry.DeletedUtc is null)
            .ToArray();

    private static string TryDeleteShortcutForGame(string gameId, string shortcutPath)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(shortcutPath)) candidates.Add(shortcutPath);
        var detected = FindLauncherShortcutPath(gameId);
        if (!string.IsNullOrWhiteSpace(detected)) candidates.Add(detected);

        var launcherRoot = Path.Combine(VgcSettingsStore.LocalAppDataRoot, "launchers");
        if (Directory.Exists(launcherRoot))
        {
            candidates.AddRange(Directory.EnumerateFiles(launcherRoot, "*.lnk", SearchOption.TopDirectoryOnly)
                .Where(candidate => Path.GetFileName(candidate).Contains(gameId, StringComparison.OrdinalIgnoreCase)));
        }

        var deleted = new List<string>();
        var skipped = new List<string>();
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                if (!IsPathUnder(candidate, launcherRoot) || !Path.GetFileName(candidate).Contains(gameId, StringComparison.OrdinalIgnoreCase))
                {
                    skipped.Add(candidate);
                    continue;
                }
                File.Delete(candidate);
                deleted.Add(candidate);
            }
            catch (Exception error)
            {
                skipped.Add($"{candidate}：{error.Message}");
            }
        }

        return $"已删除 {deleted.Count} 个；未删除 {skipped.Count} 个" +
            (skipped.Count == 0 ? "" : $"：{string.Join("；", skipped)}");
    }

    private void WriteManualDeleteReport(GameRecord game, string backupPath, string shortcutResult, IReadOnlyList<string> warnings)
    {
        Directory.CreateDirectory(_diagnosticsRoot);
        var reportPath = Path.Combine(_diagnosticsRoot, $"manual-delete-{SanitizeReportFileName(game.DisplayName)}-{DateTimeOffset.Now:yyyyMMddHHmmss}.txt");
        var lines = new List<string>
        {
            $"VGC 手动删除记录 - {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}",
            "",
            "删除范围：仅 VGC SQLite 游戏记录和可确认归属的 Wrapper 快捷方式。",
            "未删除：NAS/G 盘游戏源文件、Vnite 元数据、缓存目录、存档目录。",
            "",
            $"游戏：{game.DisplayName}",
            $"Game ID：{game.GameId}",
            $"Vnite ID：{game.VniteGameId ?? ""}",
            $"SourceRoot：{game.SourceRoot}",
            $"CacheRoot：{game.CacheRoot}",
            $"ExecutablePath：{game.ExecutablePath}",
            $"数据库备份：{backupPath}",
            $"快捷方式处理：{shortcutResult}",
            ""
        };
        if (warnings.Count > 0)
        {
            lines.Add("删除前风险提示：");
            lines.AddRange(warnings.Select(item => $"- {item}"));
            lines.Add("");
        }
        lines.Add("如需恢复：关闭 Vnite 后，用数据库备份替换当前 vnite-game-cache.db，或重新接管该游戏。");
        File.WriteAllLines(reportPath, lines);
    }

    private void BackupVgcState()
    {
        try
        {
            Directory.CreateDirectory(_stateBackupRoot);
            var path = Path.Combine(_stateBackupRoot, $"vgc-state-{DateTimeOffset.Now:yyyyMMddHHmmss}.zip");
            var databasePath = VgcSettingsStore.ResolveDatabasePath();
            var tempDbSnapshot = Path.Combine(Path.GetTempPath(), $"vgc-state-db-{Guid.NewGuid():N}.db");
            try
            {
                if (File.Exists(databasePath))
                {
                    SqliteMaintenance.BackupOnline(databasePath, tempDbSnapshot, overwrite: true);
                }

                using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    if (File.Exists(tempDbSnapshot))
                    {
                        AddFileToArchive(archive, tempDbSnapshot, "data/vnite-game-cache.db");
                    }
                    var settings = VgcSettingsStore.LoadWithDiagnostics().SettingsPath;
                    if (File.Exists(settings)) AddFileToArchive(archive, settings, "config/settings.json");
                    else
                    {
                        using var writer = new StreamWriter(archive.CreateEntry("config/settings.json").Open());
                        writer.Write("{}");
                    }
                    AddDirectoryToArchive(archive, Path.Combine(VgcSettingsStore.LocalAppDataRoot, "launchers"), "launchers");
                    AddDirectoryToArchive(archive, _commandsRoot, "commands");
                }
            }
            finally
            {
                if (File.Exists(tempDbSnapshot)) File.Delete(tempDbSnapshot);
            }
            _lastUndoBackupPath = BackupDatabase(databasePath, "state-backup");
            MessageBox.Show(this, $"已备份 VGC 状态：{path}", "备份状态", MessageBoxButtons.OK, MessageBoxIcon.Information);
            OpenFileLocation(path);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"备份失败：{error.Message}", "备份状态", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void RestoreVgcState()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "选择 VGC 状态备份 zip",
            InitialDirectory = Directory.Exists(_stateBackupRoot) ? _stateBackupRoot : VgcSettingsStore.LocalAppDataRoot,
            Filter = "VGC 状态备份 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var confirm = MessageBox.Show(this, "恢复会覆盖 VGC 数据库和共享配置。不会删除 NAS/G 盘游戏源文件。\n\n建议先关闭 Vnite，是否继续？", "恢复状态", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (confirm != DialogResult.Yes) return;

        try
        {
            var databasePath = VgcSettingsStore.ResolveDatabasePath();
            _lastUndoBackupPath = BackupDatabase(databasePath, "before-state-restore");
            var tempRestoreDb = Path.Combine(Path.GetTempPath(), $"vgc-restore-db-{Guid.NewGuid():N}.db");
            try
            {
                using var archive = ZipFile.OpenRead(dialog.FileName);
                var database = archive.Entries.Single(e => e.FullName == "data/vnite-game-cache.db");
                var config = archive.Entries.Single(e => e.FullName == "config/settings.json");
                database.ExtractToFile(tempRestoreDb);
                using var reader = new StreamReader(config.Open());
                var json = reader.ReadToEnd();
                using var parsed = System.Text.Json.JsonDocument.Parse(json);
                if (parsed.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ||
                    System.Text.Json.JsonSerializer.Deserialize<VgcSettings>(json)?.SchemaVersion != 1)
                    throw new InvalidDataException("Invalid settings");
                var path = VgcSettingsStore.LoadWithDiagnostics().SettingsPath;
                var old = File.Exists(path) ? File.ReadAllBytes(path) : null;
                SqliteMaintenance.RestoreAtomic(tempRestoreDb, databasePath,
                    () => AtomicFile.WriteAllText(path, json),
                    () => { if (old == null) File.Delete(path); else AtomicFile.WriteBytes(path, old); });
            }
            finally
            {
                if (File.Exists(tempRestoreDb)) File.Delete(tempRestoreDb);
            }
            RecordOperation("restore_state_backup", null, [], $"已恢复 {dialog.FileName}", []);
            MessageBox.Show(this, $"已恢复状态。恢复前数据库备份：{_lastUndoBackupPath}", "恢复状态", MessageBoxButtons.OK, MessageBoxIcon.Information);
            LoadStatus();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"恢复失败：{error.Message}", "恢复状态", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void UndoLastOperation()
    {
        if (string.IsNullOrWhiteSpace(_lastUndoBackupPath) || !File.Exists(_lastUndoBackupPath))
        {
            MessageBox.Show(this, "当前会话没有可撤销的数据库备份。", "撤销", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var confirm = MessageBox.Show(this, $"将用备份覆盖当前 VGC 数据库：\n{_lastUndoBackupPath}\n\n建议先关闭 Vnite。是否继续？", "撤销上次操作", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (confirm != DialogResult.Yes) return;

        try
        {
            var currentPath = VgcSettingsStore.ResolveDatabasePath();
            BackupDatabase(currentPath, "before-undo");
            SqliteMaintenance.RestoreAtomic(_lastUndoBackupPath, currentPath);
            MessageBox.Show(this, "已撤销到上次操作前的数据库状态。", "撤销", MessageBoxButtons.OK, MessageBoxIcon.Information);
            LoadStatus();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"撤销失败：{error.Message}", "撤销", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void RunReleaseValidation()
    {
        try
        {
            var validationRoot = Path.Combine(_projectRoot, "dist", "current", "validation");
            Directory.CreateDirectory(validationRoot);
            var reportPath = Path.Combine(validationRoot, $"phase-7.3-release-validation-{DateTimeOffset.Now:yyyyMMddHHmmss}.md");
            var jsonPath = Path.ChangeExtension(reportPath, ".json");
            var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
            var factory = new SqliteConnectionFactory(databaseOptions);
            new MigrationRunner(factory).Initialize();
            var games = new GameRepository(factory).List();
            var simulated = Enumerable.Range(0, 1000)
                .Select(index => new GameRow(index % 7 == 0 ? "⚠" : "✓", $"模拟游戏 {index:0000}", $"sim-{index}", $"sim-{index}", ManagementIntent.Managed, "已接管", index % 7 == 0 ? "需处理" : "正常", index % 3 == 0 ? "已缓存" : "未缓存", "", index % 7 == 0 ? "模拟问题" : "", "跟随默认", index, "", @"G:\Sim", $@"E:\VniteGameCache\Games\sim-{index}", "Game.exe", "", "Game.exe"))
                .ToList();
            var watch = Stopwatch.StartNew();
            var filtered = simulated
                .Where(row => row.Name.Contains("99", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(row.Issue))
                .ToList();
            watch.Stop();
            var checks = new Dictionary<string, object?>
            {
                ["database_path"] = databaseOptions.DatabasePath,
                ["database_exists"] = File.Exists(databaseOptions.DatabasePath),
                ["game_count"] = games.Count,
                ["agent_exists"] = File.Exists(Path.Combine(AppContext.BaseDirectory, "VniteGameCache.Agent.exe")),
                ["wrapper_exists"] = File.Exists(Path.Combine(AppContext.BaseDirectory, "VniteGameCache.Wrapper.exe")),
                ["control_panel_exists"] = File.Exists(Path.Combine(AppContext.BaseDirectory, "VniteGameCache.ControlPanel.exe")),
                ["settings_status"] = VgcSettingsStore.LoadWithDiagnostics().Status.ToString(),
                ["simulated_rows"] = simulated.Count,
                ["simulated_filter_result"] = filtered.Count,
                ["simulated_filter_ms"] = watch.ElapsedMilliseconds
            };
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            File.WriteAllLines(reportPath,
            [
                "# Phase 7.3 Release Validation",
                "",
                $"- 时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}",
                $"- 数据库：{databaseOptions.DatabasePath}",
                $"- 真实记录数：{games.Count}",
                $"- 1000 行模拟筛选：{watch.ElapsedMilliseconds} ms，结果 {filtered.Count} 行",
                $"- Agent：{checks["agent_exists"]}",
                $"- Wrapper：{checks["wrapper_exists"]}",
                $"- ControlPanel：{checks["control_panel_exists"]}",
                "",
                "说明：该校验不会启动真实游戏，不会复制缓存，不会删除文件。"
            ]);
            Process.Start(new ProcessStartInfo { FileName = reportPath, UseShellExecute = true });
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"发布校验失败：{error.Message}", "发布校验", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void AddFileToArchive(ZipArchive archive, string filePath, string entryName)
    {
        if (File.Exists(filePath))
        {
            archive.CreateEntryFromFile(filePath, entryName, CompressionLevel.Fastest);
        }
    }

    private static void AddDirectoryToArchive(ZipArchive archive, string directoryPath, string entryRoot)
    {
        if (!Directory.Exists(directoryPath)) return;
        foreach (var file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(directoryPath, file).Replace('\\', '/');
            archive.CreateEntryFromFile(file, $"{entryRoot}/{relative}", CompressionLevel.Fastest);
        }
    }

    private static void ExtractArchiveFile(ZipArchive archive, string entryName, string destinationPath)
    {
        var entry = archive.GetEntry(entryName);
        if (entry is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        entry.ExtractToFile(destinationPath, overwrite: true);
    }
}
