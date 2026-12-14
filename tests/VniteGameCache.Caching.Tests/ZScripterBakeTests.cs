using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VniteGameCache.Caching.Tests;

public sealed partial class ZScripterHandoffTests
{
    private const string DictionaryFile = "ManualTransFile.json";
    private const string Words = """{"original":"译文","one\ntwo":"两行"}""";
    private static readonly ZScripterExportOptions Baked = new(BakeMToolTranslationPath: DictionaryFile);

    private static string ReadEntry(ZipArchive zip, string name)
    {
        using var stream = new StreamReader(zip.GetEntry(name)!.Open());
        return stream.ReadToEnd();
    }

    private static string[] Snapshot(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .Order().Select(p => p + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToArray();

    [Theory]
    [InlineData("Actors")]
    [InlineData("Classes")]
    [InlineData("Skills")]
    [InlineData("Items")]
    [InlineData("Weapons")]
    [InlineData("Armors")]
    [InlineData("Enemies")]
    [InlineData("States")]
    [InlineData("Troops")]
    public void BakeChangesOnlyDirectDisplayFields(string table)
    {
        using var sample = new Sample();
        sample.Write(DictionaryFile, Words);
        var path = $"data/{table}.json";
        sample.Write(path, """
            [null,{"id":1,"name":"original","nickname":"original","profile":"one\r\ntwo","description":"original",
              "message1":"original","message2":"original","message3":"original","message4":"original",
              "note":"original","nested":{"name":"original"},"traits":[{"name":"original"}],"flag":true},
              {"id":2,"name":42,"nickname":false,"profile":{"name":"original"}},{"name":"original"}]
            """);
        var result = sample.Service.Export(sample.Game.GameId, Baked, sample.Handoff, true);
        Assert.Equal(8, result.Replacements);
        Assert.Equal(1, result.AffectedFiles);
        using var zip = ZipFile.OpenRead(result.ZipPath);
        var data = JsonNode.Parse(ReadEntry(zip, path))!;
        Assert.Equal("两行", (string?)data[1]!["profile"]);
        Assert.Equal("译文", (string?)data[1]!["name"]);
        Assert.Equal("original", (string?)data[1]!["note"]);
        Assert.Equal("original", (string?)data[1]!["nested"]!["name"]);
        Assert.Equal("original", (string?)data[1]!["traits"]![0]!["name"]);
        Assert.True((bool)data[1]!["flag"]!);
        Assert.Equal(42, (int)data[2]!["name"]!);
        Assert.False((bool)data[2]!["nickname"]!);
        Assert.Equal("original", (string?)data[2]!["profile"]!["name"]);
        Assert.Equal("original", (string?)data[3]!["name"]);
    }

    [Fact]
    public void OutboxWithSavesSkipsPlaceholdersAndLeavesCacheAndSourceIntact()
    {
        using var sample = new Sample();
        sample.Write(DictionaryFile, """{"":""," ":" ","untranslated":"","original":"译文","other":"   "}""");
        sample.Write("data/System.json", """{"gameTitle":"original","currencyUnit":"untranslated","elements":["other",""]}""");
        sample.Write("save/file1.rmmzsave", "progress");
        var source = Snapshot(sample.Game.SourceRoot);
        var cache = Snapshot(sample.Game.CacheRoot);
        var options = Baked with { SaveDirectory = "save" };
        var preview = sample.Service.PreviewExport(sample.Game.GameId, options);
        Assert.True(preview.Ready);
        Assert.Equal(1, Assert.Single(preview.Translations).Entries);
        Assert.Equal(1, preview.Replacements);
        var result = sample.Service.Export(sample.Game.GameId, options, sample.Handoff, outbox: true);
        Assert.Equal(Path.Combine(sample.Handoff, "Outbox"), Path.GetDirectoryName(result.ZipPath));
        Assert.Equal(1, result.Replacements);
        Assert.Equal(1, result.AffectedFiles);
        using var zip = ZipFile.OpenRead(result.ZipPath);
        var system = JsonNode.Parse(ReadEntry(zip, "data/System.json"))!;
        Assert.Equal("译文", (string?)system["gameTitle"]);
        Assert.Equal("untranslated", (string?)system["currencyUnit"]);
        Assert.Equal("other", (string?)system["elements"]![0]);
        Assert.Equal("progress", ReadEntry(zip, "save/file1.rmmzsave"));
        Assert.Equal(source, Snapshot(sample.Game.SourceRoot));
        Assert.Equal(cache, Snapshot(sample.Game.CacheRoot));
    }

    [Fact]
    public void OversizedDictionaryAndSavesOnlyAreRefused()
    {
        using var sample = new Sample();
        sample.Write(DictionaryFile, Words);
        sample.Write("save/file1.rmmzsave", "base");
        Assert.False(sample.Service.PreviewExport(sample.Game.GameId, Baked with { IncludeGame = false, SaveDirectory = "save" }).Ready);
        using (var stream = File.OpenWrite(Path.Combine(sample.Game.CacheRoot, DictionaryFile))) stream.SetLength(8388609);
        Assert.False(sample.Service.PreviewExport(sample.Game.GameId, Baked).Ready);
        Assert.Throws<IOException>(() => sample.Service.Export(sample.Game.GameId, Baked, sample.Handoff, true));
    }

    [Fact]
    public void LinkedDictionaryFolderCannotEscapeCache()
    {
        using var sample = new Sample();
        var outside = Directory.CreateDirectory(sample.State).FullName;
        File.WriteAllText(Path.Combine(outside, DictionaryFile), Words);
        var link = Path.Combine(sample.Game.CacheRoot, "linked");
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("New-Item -ItemType Junction -Path $env:VGC_LINK -Target $env:VGC_EXTERNAL -ErrorAction Stop | Out-Null");
        start.Environment["VGC_LINK"] = link;
        start.Environment["VGC_EXTERNAL"] = outside;
        using var process = System.Diagnostics.Process.Start(start)!;
        Assert.True(process.WaitForExit(10000));
        Assert.Equal(0, process.ExitCode);
        try
        {
            var options = Baked with { BakeMToolTranslationPath = "linked/" + DictionaryFile };
            Assert.False(sample.Service.PreviewExport(sample.Game.GameId, options).Ready);
            Assert.Throws<IOException>(() => sample.Service.Export(sample.Game.GameId, options, sample.Handoff, true));
            Assert.False(Directory.Exists(sample.Handoff));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void SystemAndEventWhitelistPreservesScriptsNotesAndStructure()
    {
        using var sample = new Sample();
        sample.Write(DictionaryFile, Words);
        sample.Write("data/System.json", """
            {"gameTitle":"original","currencyUnit":"original","terms":{"basic":["original",3],"messages":{"ok":"original","note":"original"}},
            "elements":["original"],"skillTypes":["original"],"weaponTypes":["original"],"armorTypes":["original"],"equipTypes":["original"],
            "note":"original","other":{"name":"original"}}
            """);
        var commands = """
            [{"code":401,"parameters":["original","original"]},{"code":405,"parameters":["original"]},
             {"code":102,"parameters":[["original",true,"original"],"original"]},{"code":402,"parameters":[1,"original"]},
             {"code":355,"parameters":["original"]},{"code":655,"parameters":["original"]},
             {"code":356,"parameters":["original"]},{"code":357,"parameters":["original",{"name":"original"}]},
             {"code":108,"parameters":["original"]},{"code":408,"parameters":["original"]}]
            """;
        sample.Write("data/CommonEvents.json", "[null,{\"id\":1,\"name\":\"original\",\"list\":" + commands + "}]");
        sample.Write("data/Map002.json", "{\"events\":[null,{\"id\":1,\"pages\":[{\"list\":" + commands + "}]}],\"note\":\"original\"}");
        sample.Write("data/Other.json", commands);
        sample.Write("extra/data/CommonEvents.json", commands);
        sample.Write("data/plugins/Items.json", commands);
        sample.Write("js/plugin.js", "original");
        var result = sample.Service.Export(sample.Game.GameId, Baked, sample.Handoff, true);
        Assert.Equal(19, result.Replacements);
        Assert.Equal(3, result.AffectedFiles);
        using var zip = ZipFile.OpenRead(result.ZipPath);
        var system = JsonNode.Parse(ReadEntry(zip, "data/System.json"))!;
        Assert.Equal("译文", (string?)system["terms"]!["messages"]!["ok"]);
        Assert.Equal("original", (string?)system["terms"]!["messages"]!["note"]);
        Assert.Equal("original", (string?)system["other"]!["name"]);
        Assert.Equal(3, (int)system["terms"]!["basic"]![1]!);
        var common = JsonNode.Parse(ReadEntry(zip, "data/CommonEvents.json"))![1]!;
        Assert.Equal("original", (string?)common["name"]);
        var map = JsonNode.Parse(ReadEntry(zip, "data/Map002.json"))!;
        var expected = JsonNode.Parse(commands)!;
        expected[0]!["parameters"]![0] = "译文";
        expected[1]!["parameters"]![0] = "译文";
        expected[2]!["parameters"]![0]![0] = "译文";
        expected[2]!["parameters"]![0]![2] = "译文";
        expected[3]!["parameters"]![1] = "译文";
        Assert.True(JsonNode.DeepEquals(expected, common["list"]));
        Assert.True(JsonNode.DeepEquals(expected, map["events"]![1]!["pages"]![0]!["list"]));
        Assert.Equal(commands, ReadEntry(zip, "data/Other.json"));
        Assert.Equal(commands, ReadEntry(zip, "extra/data/CommonEvents.json"));
        Assert.Equal(commands, ReadEntry(zip, "data/plugins/Items.json"));
        Assert.Equal("original", ReadEntry(zip, "js/plugin.js"));
    }

    [Theory]
    [InlineData("", "rmmz", ".rmmzsave")]
    [InlineData("www/", "rpg", ".rpgsave")]
    public void BakedDesktopSavesRoundTripKeepsPcVersionAndSecondSlot(string prefix, string engine, string extension)
    {
        using var sample = new Sample(prefix);
        if (engine == "rpg")
            foreach (var file in Directory.GetFiles(Path.Combine(sample.Game.CacheRoot, prefix, "js"), "rmmz_*.js"))
                File.Move(file, Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileName(file).Replace("rmmz_", "rpg_")));
        var id = sample.Game.GameId;
        var directory = prefix + "save";
        var first = "file1" + extension;
        var second = "file2" + extension;
        sample.Write(directory + "/" + first, "base");
        sample.Write(directory + "/" + second, "unchanged");
        foreach (var name in new[] { DictionaryFile, "A翻译.json", "翻译文件.json" }) sample.Write(name, Words);
        sample.Write("mods/local.txt", "mod");
        sample.Write(prefix + "data/System.json", """{"gameTitle":"original"}""");
        var before = Snapshot(sample.Game.CacheRoot);
        var plain = sample.Service.Export(id, new(true, directory), sample.Handoff, true);
        var options = Baked with { SaveDirectory = directory, Deflate = true };
        var preview = sample.Service.PreviewExport(id, options);
        Assert.Equal(3, preview.Translations.Count);
        Assert.All(preview.Translations, t => Assert.Equal(2, t.Entries));
        Assert.Equal(1, preview.LocalPatchCount);
        Assert.Equal(1, preview.Replacements);
        var baked = sample.Service.Export(id, options, sample.Handoff, true);
        Assert.Equal(before, Snapshot(sample.Game.CacheRoot));
        string Version(string? exportId) => JsonNode.Parse(File.ReadAllText(Path.Combine(sample.State, $"export-{exportId}.json")))!["version"]!.GetValue<string>();
        Assert.Equal(Version(plain.ExportId), Version(baked.ExportId));
        using (var normal = ZipFile.OpenRead(plain.ZipPath))
        using (var translated = ZipFile.OpenRead(baked.ZipPath))
        {
            Assert.Contains("original", ReadEntry(normal, prefix + "data/System.json"));
            Assert.Equal("译文", (string?)JsonNode.Parse(ReadEntry(translated, prefix + "data/System.json"))!["gameTitle"]);
            Assert.Null(translated.GetEntry(DictionaryFile));
        }
        var key = baked.ExportId!;
        using (var zip = ZipFile.Open(Path.Combine(sample.Handoff, "Inbox", ZScripterHandoff.ReturnFileName(key)), ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry(first).Open())) writer.Write("mobile");
            using (var writer = new StreamWriter(zip.CreateEntry(second).Open())) writer.Write("unchanged");
        }
        var previewReturn = sample.Service.PreviewReturn(id, sample.Handoff, key);
        Assert.Equal(ZScripterReturnStatus.MobileAhead, previewReturn.Status);
        Assert.Equal(1, previewReturn.Replaced);
        Assert.Equal(0, previewReturn.Removed);
        Assert.Equal("imported", sample.Service.ApplyReturn(id, sample.Handoff, key, previewReturn.Confirmation!).Status);
        string Read(string name) => File.ReadAllText(Path.Combine(sample.Game.CacheRoot, directory, name));
        Assert.Equal("mobile", Read(first));
        Assert.Equal("unchanged", Read(second));
        Assert.Equal("undone", sample.Service.UndoReturn(id, sample.Handoff, key).Status);
        Assert.Equal("base", Read(first));
        Assert.Equal("unchanged", Read(second));
        Assert.Equal(before, Snapshot(sample.Game.CacheRoot));
    }

    [Theory]
    [InlineData("""{"a":"","a":"ok"}""")]
    [InlineData("""{"":"", "ok":"译文", "bad":false}""")]
    [InlineData("""{"":true, "ok":"译文"}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("""{"a":1}""")]
    [InlineData("""{"a":" "}""")]
    [InlineData("""{"a":"b","a":"c"}""")]
    [InlineData("""{"a":{"name":"b"}}""")]
    [InlineData("""{"":"b"}""")]
    public void MalformedDictionaryNeverProducesZip(string json)
    {
        using var sample = new Sample();
        sample.Write(DictionaryFile, json);
        Assert.False(sample.Service.PreviewExport(sample.Game.GameId, Baked).Ready);
        Assert.Throws<IOException>(() => sample.Service.Export(sample.Game.GameId, Baked, sample.Handoff, true));
        Assert.False(Directory.Exists(sample.Handoff));
    }

    [Fact]
    public void BrokenTargetCleansPartialAndBaseline()
    {
        using var sample = new Sample();
        sample.Write(DictionaryFile, Words);
        sample.Write("save/file1.rmmzsave", "base");
        sample.Write("data/Weapons.json", "[{");
        var before = Snapshot(sample.Game.CacheRoot);
        var error = Assert.Throws<IOException>(() => sample.Service.Export(sample.Game.GameId, Baked with { SaveDirectory = "save" }, sample.Handoff, true));
        Assert.Contains("Weapons.json", error.Message);
        Assert.Empty(Directory.GetFiles(sample.Handoff, "*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(sample.State));
        Assert.Equal(before, Snapshot(sample.Game.CacheRoot));
    }

    [Theory]
    [InlineData("../ManualTransFile.json")]
    [InlineData(@"\\invalid\share\ManualTransFile.json")]
    [InlineData("data/System.json")]
    [InlineData("save/ManualTransFile.json")]
    public void RejectsUnlistedOrUnsafeDictionary(string relative)
    {
        using var sample = new Sample();
        sample.Write(DictionaryFile, Words);
        sample.Write("save/ManualTransFile.json", Words);
        Assert.False(sample.Service.PreviewExport(sample.Game.GameId, Baked with { BakeMToolTranslationPath = relative }).Ready);
    }

    [Fact]
    public void RenPyReportsTranslationsButRejectsBaking()
    {
        using var sample = new Sample(seedMZ: false);
        sample.Write("renpy/__init__.py", "init");
        sample.Write("renpy/bootstrap.py", "bootstrap");
        sample.Write("game/script.rpy", "label start:");
        sample.Write("game/tl/zh/script.rpy", "translated");
        sample.Write("TrsData.bin", "translation");
        sample.Write(DictionaryFile, Words);
        var preview = sample.Service.PreviewExport(sample.Game.GameId, Baked);
        Assert.False(preview.Ready);
        Assert.Contains(preview.Translations, t => t.RelativePath == "TrsData.bin" && !t.CanBake);
        Assert.Contains(preview.Translations, t => t.RelativePath == "game/tl/" && !t.CanBake);
    }
}
