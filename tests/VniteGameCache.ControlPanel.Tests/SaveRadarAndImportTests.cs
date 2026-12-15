using Microsoft.Data.Sqlite;
using VniteGameCache.Caching;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel.Tests;

[CollectionDefinition("Radar UI", DisableParallelization = true)]
public sealed class RadarUiCollection { }

[Collection("Radar UI")]
public sealed class SaveRadarAndImportTests
{
    [Fact]
    public void PatchDialogGroupsChangesAndOffersMatchingBackupOnlyAfterRemoval()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var root = Directory.CreateTempSubdirectory("vgc-patch-ui-");
            var previous = Environment.GetEnvironmentVariable("VGC_DATA_ROOT");
            try
            {
                Environment.SetEnvironmentVariable("VGC_DATA_ROOT", root.FullName);
                var db = Path.Combine(root.FullName, "test.db");
                var factory = new SqliteConnectionFactory(new DatabaseOptions(db));
                new MigrationRunner(factory).Initialize();
                var id = Guid.NewGuid().ToString();
                var cache = Path.Combine(root.FullName, "cache");
                var mods = Directory.CreateDirectory(Path.Combine(cache, "mods")).FullName;
                var file = Path.Combine(mods, "extra.txt");
                File.WriteAllText(file, "local");
                File.WriteAllText(Path.Combine(cache, "slot.sav"), "save");
                File.WriteAllText(Path.Combine(cache, "notes.txt"), "extra");
                File.WriteAllText(Path.Combine(cache, "A翻译.json"), "translation");
                new GameRepository(factory).Create(new GameRecord
                {
                    GameId = id, DisplayName = "Fixture", SourceRoot = Path.Combine(root.FullName, "source"),
                    CacheRoot = cache, WorkingDirectory = cache, ExecutablePath = Path.Combine(cache, "test.exe"),
                    CacheStatus = CacheStatus.Ready
                });
                new FileEntryRepository(factory).UpsertMany([new FileEntryRecord
                    { GameId = id, RelativePath = "test.exe", SizeBytes = 3, ModifiedUtc = DateTimeOffset.UtcNow }]);
                string summary = "";
                using var dialog = MainForm.BuildPatchDialog(id, db, s => summary = s);
                dialog.Opacity = 0;
                dialog.ShowInTaskbar = false;
                dialog.Show();
                var bar = dialog.Controls.OfType<FlowLayoutPanel>().Single();
                Button Button(string text) => bar.Controls.OfType<Button>().Single(b => b.Text == text);
                void WaitForIdle()
                {
                    var start = System.Diagnostics.Stopwatch.StartNew();
                    do { Application.DoEvents(); Thread.Sleep(5); }
                    while (!bar.Enabled && start.Elapsed < TimeSpan.FromSeconds(10));
                    Assert.True(bar.Enabled);
                }
                WaitForIdle();
                Assert.Contains("补丁 / Mod", summary);
                Assert.Contains("5 B", summary);
                var rows = dialog.Controls.OfType<ListView>().Single();
                Assert.True(rows.CheckBoxes && rows.FullRowSelect && rows.View == View.Details);
                Assert.Equal(4, rows.Items.Count);
                Assert.Single(rows.CheckedItems);
                var saveRow = rows.Items.Cast<ListViewItem>().Single(r => r.Text == "存档");
                saveRow.Checked = true;
                Assert.False(saveRow.Checked);
                Assert.Contains("存档雷达", dialog.Controls.OfType<Label>().Single().Text);
                Button("全选可备份项").PerformClick();
                Assert.Equal(3, rows.CheckedItems.Count);
                Button("清空勾选").PerformClick();
                Assert.False(Button("备份补丁到保险箱").Enabled);
                Button("仅选补丁").PerformClick();
                Assert.Single(rows.CheckedItems);
                Assert.True(Button("备份补丁到保险箱").Enabled);
                Button("备份补丁到保险箱").PerformClick();
                WaitForIdle();
                Assert.Contains("已备份", dialog.Controls.OfType<Label>().Single().Text);
                Assert.False(Button("还原匹配补丁").Enabled);
                File.Delete(file);
                Button("重新扫描").PerformClick();
                WaitForIdle();
                Assert.True(Button("还原匹配补丁").Enabled);
                dialog.Close();
            }
            catch (Exception error) { failure = error; }
            finally
            {
                Environment.SetEnvironmentVariable("VGC_DATA_ROOT", previous);
                SqliteConnection.ClearAllPools();
                root.Delete(true);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(35)));
        Assert.Null(failure);
    }

    [Fact]
    public void RadarDialogLoadsOptionsScansAndSnapshots()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var root = Directory.CreateTempSubdirectory("vgc-radar-ui-");
            var previous = Environment.GetEnvironmentVariable("VGC_DATA_ROOT");
            try
            {
                Environment.SetEnvironmentVariable("VGC_DATA_ROOT", root.FullName);
                var db = Path.Combine(root.FullName, "test.db");
                var factory = new SqliteConnectionFactory(new DatabaseOptions(db));
                new MigrationRunner(factory).Initialize();
                var game = Guid.NewGuid().ToString();
                var cache = Path.Combine(root.FullName, "cache");
                var save = Directory.CreateDirectory(Path.Combine(cache, "save")).FullName;
                File.WriteAllText(Path.Combine(save, "slot"), "one");
                new GameRepository(factory).Create(new GameRecord
                {
                    GameId = game, DisplayName = "Fixture", SourceRoot = Path.Combine(root.FullName, "source"),
                    CacheRoot = cache, WorkingDirectory = cache, ExecutablePath = Path.Combine(cache, "test.exe"),
                    CacheStatus = CacheStatus.Ready
                });
                var profile = new SaveProfileService(factory).AddOrUpdate(new(game, "Fixture",
                    SaveProfileSourceType.Absolute, save, Path.Combine(root.FullName, "backup")));
                SaveRadar.Write(SaveRadar.OptionsPath(game), new RadarProfileOptions(profile.SaveProfileId, 7));
                using var dialog = MainForm.BuildSaveRadar(game, "", db);
                dialog.Opacity = 0;
                dialog.ShowInTaskbar = false;
                dialog.Show();
                var layout = Assert.IsType<TableLayoutPanel>(dialog.Controls[0]);
                var controls = layout.Controls.OfType<FlowLayoutPanel>().SelectMany(p => p.Controls.Cast<Control>()).ToList();
                void WaitForIdle()
                {
                    Application.DoEvents();
                    var start = System.Diagnostics.Stopwatch.StartNew();
                    while (!layout.Enabled && start.Elapsed < TimeSpan.FromSeconds(10))
                    {
                        Application.DoEvents();
                        Thread.Sleep(5);
                    }
                    Assert.True(layout.Enabled);
                }
                WaitForIdle();
                Assert.True(controls.OfType<CheckBox>().Single(c => c.Text.Contains("自动快照")).Checked);
                var filter = controls.OfType<CheckBox>().Single(c => c.Text == "只看已固定");
                Assert.False(filter.Checked);
                Assert.Equal(7, controls.OfType<NumericUpDown>().Single().Value);
                controls.OfType<Button>().Single(b => b.Text == "扫描已有存档").PerformClick();
                WaitForIdle();
                Assert.Contains(save, ((ListBox)layout.GetControlFromPosition(0, 1)!).Text);
                controls.OfType<Button>().Single(b => b.Text == "立即手动快照").PerformClick();
                WaitForIdle();
                var history = (ListBox)layout.GetControlFromPosition(0, 5)!;
                Assert.Contains("手动", history.Text);
                var toggle = controls.OfType<Button>().Single(b => b.Text == "固定 / 取消固定");
                toggle.PerformClick();
                WaitForIdle();
                filter.Checked = true;
                WaitForIdle();
                Assert.Contains("★", history.Text);
                toggle.PerformClick();
                WaitForIdle();
                Assert.Empty(history.Items);
                dialog.Close();
            }
            catch (Exception error) { failure = error; }
            finally
            {
                Environment.SetEnvironmentVariable("VGC_DATA_ROOT", previous);
                SqliteConnection.ClearAllPools();
                root.Delete(true);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(35)));
        Assert.Null(failure);
    }

    [Fact]
    public void RadarId_always_prefers_internal_game_id_over_vnite_id()
    {
        var internalId = Guid.NewGuid().ToString("D");
        var vniteId = Guid.NewGuid().ToString("D");

        Assert.Equal(internalId, MainForm.RadarId(vniteId, internalId));
        Assert.Equal(internalId, MainForm.RadarId(string.Empty, internalId));
        Assert.Equal(vniteId, MainForm.RadarId(vniteId, string.Empty));
    }

    [Fact]
    public void SaveManagement_requests_vnite_save_path_only_after_confirmation_and_import()
    {
        var repoRoot = FindRepoRoot();
        var source = File.ReadAllText(Path.Combine(repoRoot, "src", "VniteGameCache.ControlPanel", "MainForm.SaveManagement.cs"));
        var confirmIndex = source.IndexOf("if (confirm != DialogResult.Yes) return;", StringComparison.Ordinal);
        var importIndex = source.IndexOf("service.Import(", StringComparison.Ordinal);
        var requestIndex = source.IndexOf("RequestAppendVniteSavePath(", StringComparison.Ordinal);

        Assert.True(confirmIndex > 0);
        Assert.True(importIndex > confirmIndex);
        Assert.True(requestIndex > importIndex);
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VniteGameCache.sln"))) return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate VniteGameCache.sln");
    }
}
