using VniteGameCache.LibraryImport;

namespace VniteGameCache.LibraryImport.Tests;

public sealed class ArchiveFingerprintTests
{
    [Fact]
    public void Reads_non_executable_evidence_from_existing_archive_listing()
    {
        const string list = """
            ----------
            Path = packed/game.exe
            Size = 10

            Path = packed/www/js/rpg_core.js
            Size = 20

            Path = packed/UnityPlayer.dll
            Folder = +
            """;
        var result = ArchivePreview.FingerprintListing(list);
        Assert.NotNull(result);
        Assert.Equal("RPG Maker MV", result.PrimaryEngine);
        Assert.Equal("packed/www/js/rpg_core.js", Assert.Single(Assert.Single(result.Candidates).Evidence));
        Assert.Equal(new[] { "packed/game.exe" }, ArchivePreview.ParseListing("fixture.zip", list).ExecutableCandidates);
    }
}
