using System.Text.Json;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void ImportSaveForSelectedGame()
    {
        if (GetSelectedRow() is not { } row || string.IsNullOrWhiteSpace(row.GameId))
        {
            MessageBox.Show(this, "请先选择一个已接管游戏。", "同步存档", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var vniteGameId = !string.IsNullOrWhiteSpace(row.VniteId) ? row.VniteId : null;
        var savePaths = vniteGameId is not null ? ReadVniteSavePaths(vniteGameId) : [];
        var targetPath = savePaths.Count switch
        {
            0 => ChooseNewSaveTarget(row),
            1 => savePaths[0],
            _ => ChooseSaveTarget(savePaths)
        };
        if (string.IsNullOrWhiteSpace(targetPath)) return;

        using var dialog = new FolderBrowserDialog
        {
            Description = "选择要导入/同步到游戏存档目录的存档文件夹。导入前会自动备份当前目标存档。",
            UseDescriptionForTitle = true,
            InitialDirectory = Directory.Exists(row.SourceRoot) ? row.SourceRoot : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath)) return;

        var confirm = MessageBox.Show(
            this,
            $"将把下面文件夹的内容导入到游戏存档目录。\n\n来源：{dialog.SelectedPath}\n目标：{targetPath}\n\n导入前会自动备份目标目录。是否继续？",
            "同步存档",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);
        if (confirm != DialogResult.Yes) return;

        try
        {
            var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
            _lastUndoBackupPath = BackupDatabase(databaseOptions.DatabasePath, "manual-update-selected-record");
            var factory = new SqliteConnectionFactory(databaseOptions);
            new MigrationRunner(factory).Initialize();
            var service = new SaveProfileService(factory);
            var profile = service.AddOrUpdate(new SaveProfileCreateRequest(
                row.GameId,
                $"{row.Name} - Vnite 存档路径",
                SaveProfileSourceType.Absolute,
                targetPath,
                null,
                true), persist: false);
            var result = service.Import(profile, dialog.SelectedPath);
            var requestedVnitePathWrite = false;
            if (savePaths.Count == 0 && vniteGameId is not null)
            {
                RequestAppendVniteSavePath(vniteGameId, targetPath);
                requestedVnitePathWrite = true;
            }
            var vnitePathMessage = requestedVnitePathWrite
                ? "\n已请求插件把目标目录追加写入 Vnite 存档路径；Vnite 正在运行时通常 30 秒内生效。"
                : "";
            MessageBox.Show(
                this,
                $"同步完成。\n导入文件数：{result.ImportedFileCount}\n自动备份：{result.PreImportBackup.BackupPath}{vnitePathMessage}",
                "同步存档",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"同步失败：{error.Message}", "同步存档", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private string ChooseNewSaveTarget(GameRow row)
    {
        var initialDirectory = Directory.Exists(row.SourceRoot)
            ? row.SourceRoot
            : Directory.Exists(row.CacheRoot)
                ? row.CacheRoot
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        using var dialog = new FolderBrowserDialog
        {
            Description = "Vnite 还没有这个游戏的存档路径。请选择游戏实际读取/写入存档的目标目录，通常是游戏根目录下的 save、Save 或 saves 文件夹。",
            UseDescriptionForTitle = true,
            InitialDirectory = initialDirectory
        };
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.SelectedPath : "";
    }

    private string ChooseSaveTarget(IReadOnlyList<string> savePaths)
    {
        using var form = new Form
        {
            Text = "选择目标存档目录",
            Width = 720,
            Height = 260,
            StartPosition = FormStartPosition.CenterParent
        };
        var list = new ListBox { Dock = DockStyle.Fill };
        foreach (var savePath in savePaths) list.Items.Add(savePath);
        list.SelectedIndex = 0;
        var ok = new Button { Text = "确定", Dock = DockStyle.Bottom, DialogResult = DialogResult.OK };
        form.Controls.Add(list);
        form.Controls.Add(ok);
        form.AcceptButton = ok;
        return form.ShowDialog(this) == DialogResult.OK && list.SelectedItem is string selected ? selected : "";
    }

    private List<string> ReadVniteSavePaths(string gameId)
    {
        var path = Path.Combine(_diagnosticsRoot, "vnite-save-paths-latest.json");
        if (!File.Exists(path)) return [];

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (!root.TryGetProperty("sampled_games", out var games) || games.ValueKind != JsonValueKind.Array) return [];
            foreach (var game in games.EnumerateArray())
            {
                if (!string.Equals(GetString(game, "game_id"), gameId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!game.TryGetProperty("save_paths", out var paths) || paths.ValueKind != JsonValueKind.Array) return [];
                return paths.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? "")
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
        catch (JsonException)
        {
        }

        return [];
    }

    private void RequestAppendVniteSavePath(string gameId, string savePath)
    {
        Directory.CreateDirectory(_commandsRoot);
        var requestPath = Path.Combine(_commandsRoot, $"set-save-path-{Guid.NewGuid():N}-request.json");
        var payload = JsonSerializer.Serialize(new
        {
            command = "append-vnite-save-path",
            game_id = gameId,
            save_path = Path.GetFullPath(savePath),
            requested_utc = DateTimeOffset.UtcNow
        }, new JsonSerializerOptions { WriteIndented = true });
        WriteAllTextAtomic(requestPath, payload);
    }
}
