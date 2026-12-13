using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void RecordOperation(string operationType, string? gameId, IReadOnlyList<GameRow> rows, string changedSummary, IReadOnlyList<string> warnings)
    {
        try
        {
            var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
            var factory = new SqliteConnectionFactory(databaseOptions);
            new MigrationRunner(factory).Initialize();
            using var connection = factory.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO operation_records (
                  operation_id, operation_type, game_id, status, created_utc, updated_utc,
                  started_utc, completed_utc, requested_changes_json, steps_json,
                  changed_items_json, warnings_json, error, rollback_status)
                VALUES (
                  $operation_id, $operation_type, $game_id, $status, $created_utc, $updated_utc,
                  $started_utc, $completed_utc, $requested_changes_json, $steps_json,
                  $changed_items_json, $warnings_json, NULL, $rollback_status);
                """;
            var now = DateTimeOffset.UtcNow;
            command.Parameters.AddWithValue("$operation_id", Guid.NewGuid().ToString());
            command.Parameters.AddWithValue("$operation_type", operationType);
            command.Parameters.AddWithValue("$game_id", string.IsNullOrWhiteSpace(gameId) ? DBNull.Value : gameId);
            command.Parameters.AddWithValue("$status", OperationStatus.Completed.ToString());
            command.Parameters.AddWithValue("$created_utc", now.ToString("O"));
            command.Parameters.AddWithValue("$updated_utc", now.ToString("O"));
            command.Parameters.AddWithValue("$started_utc", now.ToString("O"));
            command.Parameters.AddWithValue("$completed_utc", now.ToString("O"));
            command.Parameters.AddWithValue("$requested_changes_json", JsonSerializer.Serialize(new { rows = rows.Select(row => new { row.GameId, row.Name }) }));
            command.Parameters.AddWithValue("$steps_json", JsonSerializer.Serialize(new[] { changedSummary }));
            command.Parameters.AddWithValue("$changed_items_json", JsonSerializer.Serialize(rows.Select(row => row.GameId)));
            command.Parameters.AddWithValue("$warnings_json", JsonSerializer.Serialize(warnings));
            command.Parameters.AddWithValue("$rollback_status", string.IsNullOrWhiteSpace(_lastUndoBackupPath) ? "" : $"database_backup:{_lastUndoBackupPath}");
            command.ExecuteNonQuery();
        }
        catch
        {
        }
    }

    private void UpsertManualExecutableSelection(GameRow row, string sourceRoot, string executablePath)
    {
        try
        {
            var existing = HasExistingGameRecord(row);
            var record = SaveManualExecutableSelection(row, sourceRoot, executablePath, null);
            WriteAdoptRequest([record.VniteGameId ?? record.GameId], 1);
            MessageBox.Show(
                this,
                existing
                    ? "已更新真实启动程序；已写入接管修复请求。下次启动会重新缓存并从缓存目录启动。"
                    : "已保存启动程序并创建 VGC 接管记录；已写入接管请求。请等待 Vnite 插件处理后刷新。",
                "VGC 控制台",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            LoadStatus();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"保存启动程序失败：{error.Message}", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private GameRecord SaveManualExecutableSelection(GameRow row, string sourceRoot, string executablePath, GameLaunchModeOverride? launchModeOverride)
    {
        if (string.IsNullOrWhiteSpace(row.GameId))
        {
            throw new PersistenceException("missing_game_id", "这个候选没有 Game ID，不能写入接管记录。请先在 Vnite 中确认游戏条目存在。");
        }

        var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
        var factory = new SqliteConnectionFactory(databaseOptions);
        new MigrationRunner(factory).Initialize();
        var repository = new GameRepository(factory);
        var existing = repository.GetById(row.GameId) ?? repository.GetByVniteGameId(row.VniteId) ?? repository.GetByVniteGameId(row.GameId);
        var now = DateTimeOffset.UtcNow;
        var workingDirectory = Path.GetDirectoryName(executablePath) ?? sourceRoot;
        var gameId = existing?.GameId ?? row.GameId;
        var settings = VgcSettingsStore.LoadRequired();
        var cacheRoot = existing?.CacheRoot;
        if (string.IsNullOrWhiteSpace(cacheRoot))
        {
            cacheRoot = BuildCacheRoot(settings.DefaultCacheRoot, sourceRoot, gameId);
        }

        var mode = launchModeOverride ?? existing?.LaunchModeOverride ?? GameLaunchModeOverride.Inherit;
        var record = existing is null
            ? new GameRecord
            {
                GameId = gameId,
                VniteGameId = string.IsNullOrWhiteSpace(row.VniteId) ? row.GameId : row.VniteId,
                DisplayName = string.IsNullOrWhiteSpace(row.Name) ? Path.GetFileName(sourceRoot) : row.Name,
                SourceRoot = sourceRoot,
                CacheRoot = cacheRoot,
                ExecutablePath = executablePath,
                WorkingDirectory = workingDirectory,
                ExecutableRelativePath = TryRelative(sourceRoot, executablePath),
                WorkingDirectoryRelativePath = TryRelative(sourceRoot, workingDirectory),
                ManagementIntent = ManagementIntent.Managed,
                LaunchModeOverride = mode,
                CacheStatus = CacheStatus.NotCached,
                CreatedUtc = now,
                UpdatedUtc = now
            }
            : existing with
            {
                SourceRoot = sourceRoot,
                ExecutablePath = executablePath,
                WorkingDirectory = workingDirectory,
                ExecutableRelativePath = TryRelative(sourceRoot, executablePath),
                WorkingDirectoryRelativePath = TryRelative(sourceRoot, workingDirectory),
                ManagementIntent = ManagementIntent.Managed,
                LaunchModeOverride = mode,
                CacheStatus = CacheStatus.NotCached,
                UpdatedUtc = now
            };

        repository.Upsert(record);
        return record;
    }

    private bool HasExistingGameRecord(GameRow row)
    {
        if (string.IsNullOrWhiteSpace(row.GameId)) return false;
        var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
        var factory = new SqliteConnectionFactory(databaseOptions);
        new MigrationRunner(factory).Initialize();
        var repository = new GameRepository(factory);
        return repository.GetById(row.GameId) is not null ||
               repository.GetByVniteGameId(row.VniteId) is not null ||
               repository.GetByVniteGameId(row.GameId) is not null;
    }
    private void UpdateManagedGame(string gameId, Func<GameRecord, GameRecord> update, string successMessage) =>
        UpdateManagedGamePartial(gameId, (repository, game) => repository.Update(update(game)), successMessage);

    private void UpdateManagedGamePartial(string gameId, Action<GameRepository, GameRecord> apply, string successMessage)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            MessageBox.Show(this, "未接管游戏不能直接修改 VGC 数据库，请先一键修复接管。", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try
        {
            var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
            var factory = new SqliteConnectionFactory(databaseOptions);
            new MigrationRunner(factory).Initialize();
            var repository = new GameRepository(factory);
            var game = repository.GetById(gameId);
            if (game is null)
            {
                MessageBox.Show(this, "数据库里找不到这个游戏记录，请先一键修复接管。", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            apply(repository, game);
            MessageBox.Show(this, successMessage, "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Information);
            LoadStatus();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"更新失败：{error.Message}", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void RequestAdoptRepair()
    {
        Directory.CreateDirectory(_commandsRoot);
        var requestPath = Path.Combine(_commandsRoot, "adopt-existing-request.json");
        var payload = JsonSerializer.Serialize(new
        {
            command = "adopt-existing-apply",
            max_count = 100,
            requested_utc = DateTimeOffset.UtcNow
        }, new JsonSerializerOptions { WriteIndented = true });
        WriteAllTextAtomic(requestPath, payload);
        _adoptStatus.Text = "已写入接管请求；等待 Vnite 插件处理，稍后会自动刷新";
        var refreshTimer = new System.Windows.Forms.Timer { Interval = 12_000 };
        refreshTimer.Tick += (_, _) =>
        {
            refreshTimer.Stop();
            refreshTimer.Dispose();
            LoadStatus();
        };
        refreshTimer.Start();
        MessageBox.Show(this, "已请求插件执行接管修复。Vnite 正在运行时通常 10 秒内处理；控制台会自动刷新一次。", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
