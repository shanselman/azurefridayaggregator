using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AFAF;

namespace AzureFridayAggregator.Tests;

public class EpisodeResponseTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"episodes\":null}")]
    [InlineData("{\"episodes\":{}}")]
    public async Task MalformedHierarchyAfter120EpisodesFails(string terminal)
    {
        using var client = CreateClient(120, terminal: terminal);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => DocsToDump.GetEpisodeList(client, null));

        Assert.Contains("Episode list", error.Message);
        Assert.Contains("page 4", error.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("42")]
    public async Task MalformedDetailsAfter120EpisodesFails(string details)
    {
        using var client = CreateClient(120, lastDetails: details);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => DocsToDump.GetEpisodeList(client, null));

        Assert.Contains("Batch details", error.Message);
        Assert.Contains("page 3", error.Message);
    }

    [Fact]
    public async Task ValidPagesWithOptionalMissingMetadataProduceAllThreeExports()
    {
        using var client = CreateClient(120);
        var episodes = await DocsToDump.GetEpisodeList(client, null);

        Assert.Equal(120, episodes.Count);
        Assert.Equal("id-0", episodes[0].entryId);
        Assert.Equal("", episodes[0].highQualityVideoUrl);
        Assert.All(episodes, ep => Assert.Equal("", ep.captionsUrlEnUs));

        foreach (var format in Enum.GetValues<Format>())
        {
            using var stream = new MemoryStream();
            await DocsToDump.DumpDoc(stream, episodes, format);
            stream.Position = 0;
            if (format == Format.Json)
            {
                using var json = JsonDocument.Parse(stream);
                Assert.Equal(120, json.RootElement.GetArrayLength());
            }
            else
            {
                var xml = XDocument.Load(stream);
                Assert.Equal(120, xml.Descendants("item").Count());
                Assert.Equal(format == Format.RssAudio ? 120 : 119,
                    xml.Descendants("enclosure").Count());
            }
        }
    }

    [Theory]
    [InlineData(99, false)]
    [InlineData(100, true)]
    public async Task ExistingMinimumRemainsUnchanged(int count, bool accepted)
    {
        using var client = CreateClient(count);
        if (accepted)
            Assert.Equal(count, (await DocsToDump.GetEpisodeList(client, null)).Count);
        else
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => DocsToDump.GetEpisodeList(client, null));
    }

    private static HttpClient CreateClient(int count,
        string terminal = "{\"episodes\":[]}", string? lastDetails = null)
    {
        var responses = new Queue<(string Path, string Body)>();
        for (int start = 0; start < count; start += 30)
        {
            var episodes = new JsonArray();
            var details = new JsonArray();
            var ids = new List<string>();
            for (int i = start; i < Math.Min(start + 30, count); i++)
            {
                string id = $"id-{i}";
                ids.Add(id);
                episodes.Add(new JsonObject
                {
                    ["entryId"] = id,
                    ["title"] = $"Synthetic episode {i}",
                    ["url"] = $"/shows/azure-friday/synthetic-{i}",
                    ["description"] = "**Synthetic** description",
                    ["uploadDate"] = new DateTime(2026, 1, 1, 0, 0, 0,
                        DateTimeKind.Utc).AddDays(-i).ToString("O")
                });
                var video = new JsonObject { ["audioUrl"] = "https://example.invalid/audio.mp3" };
                if (i != 0)
                    video["highQualityVideoUrl"] = "https://example.invalid/video.mp4";
                details.Add(new JsonObject
                {
                    ["entry"] = new JsonObject { ["id"] = id, ["publicVideo"] = video }
                });
            }
            // A malformed individual detail remains tolerated, unlike a malformed envelope.
            details.Add(new JsonObject
            {
                ["entry"] = new JsonObject { ["id"] = "id-0", ["publicVideo"] = false }
            });
            responses.Enqueue(($"/api/hierarchy/shows/azure-friday/episodes?page={start / 30}&pageSize=30&orderBy=uploaddate%20desc",
                new JsonObject { ["episodes"] = episodes }.ToJsonString()));
            responses.Enqueue(($"/api/video/public/v1/entries/batch?ids={string.Join(",", ids)}",
                start + 30 >= count && lastDetails != null ? lastDetails : details.ToJsonString()));
        }
        responses.Enqueue(($"/api/hierarchy/shows/azure-friday/episodes?page={(count + 29) / 30}&pageSize=30&orderBy=uploaddate%20desc",
            terminal));
        return new HttpClient(new FixtureHandler(responses))
        {
            BaseAddress = new Uri("https://example.invalid")
        };
    }

    private sealed class FixtureHandler(Queue<(string Path, string Body)> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.NotEmpty(responses);
            var response = responses.Dequeue();
            Assert.Equal(response.Path, request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response.Body, Encoding.UTF8, "application/json")
            });
        }
    }
}
