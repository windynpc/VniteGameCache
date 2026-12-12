using System.IO.Compression;
using VniteGameCache.Caching;

namespace VniteGameCache.Caching.Tests;

public sealed partial class ZScripterHandoffTests
{
    [Theory]
    [InlineData("base", "base", ZScripterReturnStatus.Identical)]
    [InlineData("same new", "same new", ZScripterReturnStatus.Identical)]
    [InlineData("pc new", "base", ZScripterReturnStatus.PcAhead)]
    [InlineData("base", "mobile new", ZScripterReturnStatus.MobileAhead)]
    [InlineData("pc new", "mobile new", ZScripterReturnStatus.Conflict)]
    public void Return_uses_the_export_baseline_and_never_overwrites_conflict(string pc, string mobile, ZScripterReturnStatus expected)
    {
        using var sample = new Sample();
        var id = ExportWithSave(sample);
        sample.Write("save/file1.rmmzsave", pc);
        var inbox = WriteReturn(sample, id, "file1.rmmzsave", mobile);
        var save = Path.Combine(sample.Game.CacheRoot, "save", "file1.rmmzsave");
        var preview = sample.Service.PreviewReturn(sample.Game.GameId, sample.Handoff, id);
        Assert.Equal(expected, preview.Status);
        Assert.Equal(pc, File.ReadAllText(save));
        var result = sample.Service.ApplyReturn(sample.Game.GameId, sample.Handoff, id, preview.Confirmation!);
        if (expected == ZScripterReturnStatus.MobileAhead)
        {
            Assert.Equal("imported", result.Status);
            Assert.Equal(mobile, File.ReadAllText(save));
            Assert.False(File.Exists(inbox));
            Assert.True(File.Exists(Path.Combine(sample.Handoff, "Imported", Path.GetFileName(inbox))));
            var snapshot = Path.Combine(sample.State, $"import-{id}", "pc", "file1.rmmzsave");
            Assert.Equal(pc, File.ReadAllText(snapshot));
            sample.Write("save/file1.rmmzsave", "further progress");
            Assert.Throws<IOException>(() => sample.Service.UndoReturn(sample.Game.GameId, sample.Handoff, id));
            Assert.Equal("further progress", File.ReadAllText(save));
            sample.Write("save/file1.rmmzsave", mobile);
            Assert.Equal("undone", sample.Service.UndoReturn(sample.Game.GameId, sample.Handoff, id).Status);
            Assert.Equal(pc, File.ReadAllText(save));
            Assert.Equal("undone", sample.Service.UndoReturn(sample.Game.GameId, sample.Handoff, id).Status);
        }
        else
        {
            Assert.Equal(pc, File.ReadAllText(save));
            Assert.True(File.Exists(inbox));
            if (expected == ZScripterReturnStatus.Conflict)
            {
                Assert.Equal("conflict_saved", result.Status);
                Assert.Equal(pc, File.ReadAllText(Path.Combine(result.Path!, "PC", "file1.rmmzsave")));
                using var zip = ZipFile.OpenRead(Path.Combine(result.Path!, "Mobile.zip"));
                using var input = new StreamReader(Assert.Single(zip.Entries).Open());
                Assert.Equal(mobile, input.ReadToEnd());
            }
        }
    }

    [Theory]
    [InlineData(false, ZScripterReturnStatus.MissingBaseline)]
    [InlineData(true, ZScripterReturnStatus.VersionMismatch)]
    public void Return_pauses_without_baseline_or_matching_version(bool changeVersion, ZScripterReturnStatus expected)
    {
        using var sample = new Sample();
        var id = ExportWithSave(sample);
        var inbox = WriteReturn(sample, id, "file1.rmmzsave", "mobile new");
        if (changeVersion) sample.Write("js/rmmz_core.js", new string('y', 512));
        else File.Delete(Path.Combine(sample.State, $"export-{id}.json"));
        var result = sample.Service.PreviewReturn(sample.Game.GameId, sample.Handoff, id);
        Assert.Equal(expected, result.Status);
        Assert.Null(result.Confirmation);
        Assert.True(File.Exists(inbox));
        Assert.Equal("base", File.ReadAllText(Path.Combine(sample.Game.CacheRoot, "save", "file1.rmmzsave")));
    }

    [Fact]
    public void Return_rejects_unsafe_members_and_revalidates_confirmation()
    {
        using var sample = new Sample();
        var id = ExportWithSave(sample);
        var inbox = WriteReturn(sample, id, "../escaped.rmmzsave", "bad");
        Assert.Throws<IOException>(() => sample.Service.PreviewReturn(sample.Game.GameId, sample.Handoff, id));
        File.Delete(inbox);
        WriteReturn(sample, id, "CON.rmmzsave", "invalid device name");
        Assert.Throws<IOException>(() => sample.Service.PreviewReturn(sample.Game.GameId, sample.Handoff, id));
        File.Delete(inbox);
        WriteReturn(sample, id, "file1.rmmzsave", "mobile new");
        var preview = sample.Service.PreviewReturn(sample.Game.GameId, sample.Handoff, id);
        sample.Write("save/file1.rmmzsave", "PC was edited after preview");
        Assert.Throws<IOException>(() => sample.Service.ApplyReturn(sample.Game.GameId, sample.Handoff, id, preview.Confirmation!));
        Assert.Equal("PC was edited after preview", File.ReadAllText(Path.Combine(sample.Game.CacheRoot, "save", "file1.rmmzsave")));
        Assert.False(File.Exists(Path.Combine(sample.Game.CacheRoot, "escaped.rmmzsave")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interrupted_return_rolls_back_or_finishes_after_verifying_swap(bool switched)
    {
        using var sample = new Sample();
        var id = ExportWithSave(sample);
        var inbox = WriteReturn(sample, id, "file1.rmmzsave", "mobile new");
        var preview = sample.Service.PreviewReturn(sample.Game.GameId, sample.Handoff, id);
        var imported = sample.Service.ApplyReturn(sample.Game.GameId, sample.Handoff, id, preview.Confirmation!);
        var journal = Path.Combine(sample.State, $"import-{id}");
        var save = Path.Combine(sample.Game.CacheRoot, "save");
        var swap = Path.Combine(sample.Game.CacheRoot, $".vgc-zs-{id}-apply");
        var previous = Path.Combine(swap, "previous");
        Directory.CreateDirectory(previous);
        File.Copy(Path.Combine(journal, "pc", "file1.rmmzsave"), Path.Combine(previous, "file1.rmmzsave"));
        File.Delete(Path.Combine(journal, "imported"));
        File.Move(imported.Path!, inbox);
        if (!switched) Directory.Move(save, Path.Combine(swap, "new"));
        var recovery = sample.Service.PreviewReturn(sample.Game.GameId, sample.Handoff, id);
        Assert.Equal(ZScripterReturnStatus.RecoveryRequired, recovery.Status);
        Assert.Equal(switched, Directory.Exists(save));
        var result = sample.Service.ApplyReturn(sample.Game.GameId, sample.Handoff, id, recovery.Confirmation!);
        Assert.Equal(switched ? "imported" : "review_again", result.Status);
        Assert.Equal(switched ? "mobile new" : "base", File.ReadAllText(Path.Combine(save, "file1.rmmzsave")));
        Assert.False(Directory.Exists(swap));
    }

    [Fact]
    public void Return_rejects_a_corrupted_zip_member_even_with_matching_length()
    {
        using var sample = new Sample();
        var id = ExportWithSave(sample);
        var inbox = Path.Combine(sample.Handoff, "Inbox", ZScripterHandoff.ReturnFileName(id));
        using (var zip = ZipFile.Open(inbox, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("file1.rmmzsave", CompressionLevel.NoCompression).Open()))
            writer.Write("mobile new");
        var bytes = File.ReadAllBytes(inbox);
        var offset = 30 + BitConverter.ToUInt16(bytes, 26) + BitConverter.ToUInt16(bytes, 28);
        bytes[offset] ^= 1;
        File.WriteAllBytes(inbox, bytes);
        Assert.Contains("CRC", Assert.Throws<IOException>(() =>
            sample.Service.PreviewReturn(sample.Game.GameId, sample.Handoff, id)).Message);
    }

    private static string ExportWithSave(Sample sample)
    {
        sample.Write("save/file1.rmmzsave", "base");
        return sample.Service.Export(sample.Game.GameId, new(true, "save"), sample.Handoff, outbox: true).ExportId!;
    }

    private static string WriteReturn(Sample sample, string id, string name, string contents)
    {
        var inbox = Path.Combine(sample.Handoff, "Inbox");
        Directory.CreateDirectory(inbox);
        var path = Path.Combine(inbox, ZScripterHandoff.ReturnFileName(id));
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var output = new StreamWriter(zip.CreateEntry(name).Open());
        output.Write(contents);
        return path;
    }
}
