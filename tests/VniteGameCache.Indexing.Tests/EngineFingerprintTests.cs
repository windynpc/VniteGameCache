using VniteGameCache.Indexing;

namespace VniteGameCache.Indexing.Tests;

public sealed class EngineFingerprintTests
{
    [Theory]
    [InlineData("Packed/www/js/RPG_CORE.JS", "RPG Maker MV")]
    [InlineData("game\\js\\rmmz_core.js", "RPG Maker MZ")]
    [InlineData("Data/System.rvdata2", "RPG Maker VX Ace")]
    [InlineData("Data/System.rvdata", "RPG Maker VX")]
    [InlineData("Data/System.rxdata", "RPG Maker XP")]
    [InlineData("renpy/bootstrap.py", "Ren'Py")]
    [InlineData("krkr2.exe", "KiriKiri 2")]
    [InlineData("krkrz.exe", "KiriKiri Z")]
    [InlineData("title/Data.xp3", "KiriKiri")]
    [InlineData("title/MyGame_Data/globalgamemanagers", "Unity")]
    [InlineData("Data/BasicData/Game.dat", "Wolf RPG")]
    [InlineData("tyrano/plugins/kag/kag.js", "TyranoScript")]
    public void Identifies_builtin_variants(string path, string engine)
    {
        var result = EngineFingerprint.Detect([path]);
        Assert.Equal(engine, result.PrimaryEngine);
        Assert.Equal(path.Replace('\\', '/'), Assert.Single(Assert.Single(result.Candidates).Evidence));
    }

    [Fact]
    public void Zscripter_requires_loose_system_data_even_when_mz_is_identified()
    {
        var packed = EngineFingerprint.Detect(["Game.exe", "index.html", "js/rmmz_core.js", "backup/data/System.json"]);
        Assert.Equal("RPG Maker MZ", packed.PrimaryEngine);
        Assert.False(packed.ReferenceFlags.RpgMakerMvOrMzCandidate);

        var loose = EngineFingerprint.Detect(["js/rmmz_core.js", @"Data\SYSTEM.json"]);
        Assert.True(loose.ReferenceFlags.RpgMakerMvOrMzCandidate);
    }

    [Fact]
    public void Generic_or_unsafe_paths_do_not_identify_an_engine()
    {
        var result = EngineFingerprint.Detect(["Game.exe", "www/index.html", "save/file.dat", "../UnityPlayer.dll"]);
        Assert.Equal("Unknown", result.PrimaryEngine);
        Assert.Equal(EngineConfidence.None, result.Confidence);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public void Equally_strong_markers_keep_candidates_without_guessing_a_primary()
    {
        var result = EngineFingerprint.Detect(["www/js/rpg_core.js", "www/data/System.json", "renpy/bootstrap.py", "game/script.rpy"]);
        Assert.Equal("Unknown", result.PrimaryEngine);
        Assert.Equal(2, result.Candidates.Count);
        Assert.All(result.Candidates, candidate => Assert.Equal(EngineConfidence.High, candidate.Confidence));
        Assert.True(result.ReferenceFlags.RpgMakerMvOrMzCandidate);
        Assert.True(result.ReferenceFlags.RenPyCandidate);
        Assert.True(result.ReferenceFlags.ReferenceOnly);
    }

    [Fact]
    public void Kirikiri_variant_keeps_generic_evidence_without_a_duplicate_candidate()
    {
        var result = EngineFingerprint.Detect(["krkrz.exe", "data.xp3"]);
        Assert.Equal("KiriKiri Z", result.PrimaryEngine);
        Assert.Equal(2, Assert.Single(result.Candidates).Evidence.Count);
    }

    [Fact]
    public async Task Reads_existing_manifest_file_entries()
    {
        using var stream = new MemoryStream("""{"files":[{"relative_path":"www/js/rmmz_core.js","file_role":"ImmutableGameData"}]}"""u8.ToArray());
        Assert.Equal("RPG Maker MZ", (await EngineFingerprint.FromManifestAsync(stream)).PrimaryEngine);
    }
}
