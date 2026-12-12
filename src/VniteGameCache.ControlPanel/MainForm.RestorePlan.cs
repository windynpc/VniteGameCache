using System.Text.Json;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private bool _restoreBusy;

    private async void RunRestorePlan(TextBox output, string action)
    {
        if (_restoreBusy || !HasVnite) return;
        _restoreBusy = true;
        try
        {
            var direction = action == "undo" ? "undo" : "restore";
            output.Text = "正在等待 Vnite 插件核对启动字段…";
            var preview = await SendRestoreCommand(action == "check" ? "check" : "preview", direction, null);
            if (IsDisposed) return;
            output.Text = FormatRestoreReport(preview);
            if (action is "check" or "preview" || (preview.GetProperty("selected").GetInt32() == 0 && !preview.GetProperty("finalizeUndo").GetBoolean())) return;
            var label = direction == "undo" ? "恢复上次接管状态" : "暂停接管并还原安全条目";
            if (MessageBox.Show(this, $"{label}？\n{output.Text.Split('\n')[0]}\n仅恢复启动与监控字段。请先退出游戏。",
                label, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            var result = await SendRestoreCommand("apply", direction, preview.GetProperty("token").GetString());
            if (!IsDisposed) output.Text = FormatRestoreReport(result);
        }
        catch (Exception ex) { if (!IsDisposed) output.Text = "请重新检查可还原性。" + ex.Message; }
        finally { _restoreBusy = false; }
    }

    private string FormatRestoreReport(JsonElement result)
    {
        var rows = new List<string> { $"本轮选中 {result.GetProperty("selected")} 项。自动接管暂停：{result.GetProperty("paused")}",
            "Managed 已接管 / Restoring 待重试 / Detached 已还原 / Conflict 冲突或未知 / MissingBaseline 缺有效原入口 / Running 运行中",
            result.GetProperty("counts").ToString() };
        foreach (var item in result.GetProperty("entries").EnumerateArray())
        {
            var id = item.GetProperty("game_id").GetString();
            var name = _allRows.FirstOrDefault(r => r.VniteId == id || r.GameId == id)?.Name ?? id;
            rows.Add($"{item.GetProperty("state")}  {name}");
        }
        return string.Join(Environment.NewLine, rows);
    }

    private async Task<JsonElement> SendRestoreCommand(string action, string direction, string? token)
    {
        Directory.CreateDirectory(_commandsRoot);
        var path = Path.Combine(_commandsRoot, "restore-plan-request.json");
        var result = Path.Combine(_commandsRoot, "restore-plan-result.json");
        var id = Guid.NewGuid().ToString("N");
        if (File.Exists(path)) throw new IOException("已有请求待处理，请确认 Vnite 插件已启动。");
        var temp = path + "." + id;
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new { request_id = id, requested_utc = DateTimeOffset.UtcNow, action, direction, token }));
            File.Move(temp, path);
        }
        finally { File.Delete(temp); }
        for (var i = 0; i < 240 && !IsDisposed; i++)
        {
            await Task.Delay(500);
            if (!File.Exists(result)) continue;
            using var response = JsonDocument.Parse(await File.ReadAllTextAsync(result));
            var root = response.RootElement;
            if (!root.TryGetProperty("request_id", out var value) || value.GetString() != id) continue;
            if (root.TryGetProperty("error", out var error)) throw new IOException(error.GetString());
            return root.Clone();
        }
        throw new TimeoutException("未收到回执，执行可能仍在进行，请勿重复提交。");
    }
}
