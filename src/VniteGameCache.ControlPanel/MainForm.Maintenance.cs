using System.Text;
using System.Text.Json;

using VniteGameCache.Contracts;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private void ToggleMaintenanceMode()
    {
        var enabled = IsMaintenanceModeEnabled();
        if (!enabled)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_maintenanceModePath)!);
            var payload = JsonSerializer.Serialize(new
            {
                enabled = true,
                reason = "control_panel_manual",
                updated_utc = DateTimeOffset.UtcNow
            }, IndentedJsonOptions);
            WriteAllTextAtomic(_maintenanceModePath, payload);
            MessageBox.Show(this, "维护模式已开启。自动接管、自动迁移和自动批量写入会暂停；手动修复仍可使用。", "维护模式", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else
        {
            var confirm = MessageBox.Show(
                this,
                "退出维护模式后，插件会恢复自动接管和自动迁移。请确认当前修复已经完成。\n\n是否退出维护模式？",
                "维护模式",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (confirm != DialogResult.Yes) return;
            File.Delete(_maintenanceModePath);
            MessageBox.Show(this, "维护模式已关闭。", "维护模式", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        LoadStatus();
    }

    private bool IsMaintenanceModeEnabled()
    {
        if (!File.Exists(_maintenanceModePath)) return false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(_maintenanceModePath));
            return document.RootElement.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True;
        }
        catch
        {
            return true;
        }
    }

    private void SetMaintenanceMode(bool enabled, string reason)
    {
        if (enabled)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_maintenanceModePath)!);
            WriteAllTextAtomic(_maintenanceModePath, JsonSerializer.Serialize(new
            {
                enabled = true,
                reason,
                updated_utc = DateTimeOffset.UtcNow
            }, IndentedJsonOptions));
        }
        else
        {
            File.Delete(_maintenanceModePath);
        }
    }

    private static void WriteAllTextAtomic(string path, string content)
    {
        const string suffix = "-request.json";
        if (!path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            AtomicFile.WriteAllText(path, content);
            return;
        }
        try { AtomicFile.WriteAllText(path, content, overwrite: false); }
        catch (IOException) when (File.Exists(path))
        {
            AtomicFile.WriteAllText($"{path[..^suffix.Length]}-{Guid.NewGuid():N}{suffix}", content, overwrite: false);
        }
    }
}
