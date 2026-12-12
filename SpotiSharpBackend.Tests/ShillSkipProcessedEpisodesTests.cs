using System.Text.Json;
using SpotiSharpBackend.AudioBookshelf;
using Xunit;

namespace SpotiSharpBackend.Tests;

public class ShillSkipProcessedEpisodesTests
{
    private static List<ShillSkipEpisodeSummary> Parse(string json) =>
        JsonSerializer.Deserialize<List<ShillSkipEpisodeSummary>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    [Fact]
    public void OnlyEpisodesWithProcessingCompleteAreProcessed()
    {
        var episodes = Parse("""[{"episodeId":"done","processingComplete":true},{"episodeId":"busy","processingComplete":false}]""");

        Assert.Equal(new[] { "done" }, ShillSkipEpisodeSummary.ProcessedEpisodeIds(episodes));
    }

    [Fact]
    public void NothingProcessedYetIsAnEmptySetNotUnknown()
    {
        var episodes = Parse("""[{"episodeId":"busy","processingComplete":false}]""");

        Assert.Empty(ShillSkipEpisodeSummary.ProcessedEpisodeIds(episodes)!);
    }

    [Fact]
    public void ResponseWithoutTheFieldIsUnknown()
    {
        Assert.Null(ShillSkipEpisodeSummary.ProcessedEpisodeIds(Parse("""[{"episodeId":"old","status":"Done"}]""")));
        Assert.Null(ShillSkipEpisodeSummary.ProcessedEpisodeIds(new List<ShillSkipEpisodeSummary>()));
    }
}
