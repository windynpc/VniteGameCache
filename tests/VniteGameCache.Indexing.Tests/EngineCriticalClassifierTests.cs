using VniteGameCache.Indexing;
using VniteGameCache.Persistence;

namespace VniteGameCache.Indexing.Tests;

public sealed class EngineCriticalClassifierTests
{
    [Theory]
    [InlineData("data/System.json")]
    [InlineData("data/MapInfos.json")]
    [InlineData("www/data/System.json")]
    [InlineData("www/data/MapInfos.json")]
    [InlineData("package.json")]
    [InlineData("www/package.json")]
    public void Engine_critical_json_files_are_classified_as_immutable_game_data(string relativePath)
    {
        Assert.Equal(FileRole.ImmutableGameData, FileClassifier.Classify(relativePath, null));
    }

    [Theory]
    [InlineData("data/save/slot.json")]
    [InlineData("config/settings.json")]
    [InlineData("settings.json")]
    [InlineData("ManualTransFile.json")]
    public void Non_engine_config_json_files_remain_config(string relativePath)
    {
        Assert.Equal(FileRole.Config, FileClassifier.Classify(relativePath, null));
    }
}
