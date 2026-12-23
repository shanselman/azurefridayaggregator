 using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.ServiceModel.Syndication;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace AFAF
{
    public class DocsToDump
    {
        private const string googlePlayNS = "http://www.google.com/schemas/play-podcasts/1.0";
        private const string iTunesNS = "http://www.itunes.com/dtds/podcast-1.0.dtd";

        private const string Description = "Join Scott Hanselman every Friday as he engages one-on-one with the engineers who build the services that power Microsoft Azure as they demo capabilities, answer Scott's questions, and share their insights. Follow us at: friday.azure.com.";
        private const string coauthorName1 = "Scott Hanselman";
        private const string coauthorEmail1 = "scottha@microsoft.com";
        private const string Subtitle = "Real tech conversations with the engineers that built the Azure Cloud.";
        private const string coauthorName2 = "Rob Caron";
        private const string coauthorEmail2 = "robcaron@microsoft.com";
        const string urlMain = "/api/hierarchy/shows/azure-friday/episodes?page={0}&pageSize=30&orderBy=uploaddate%20desc";
        const string urlBatch = "/api/video/public/v1/entries/batch?ids={0}";
        private const string showName = "Azure Friday";
        private const string azureDocsShowUrl = "https://learn.microsoft.com/en-us/shows/azure-friday/";
        private const int MinExpectedEpisodes = 100;

        public static async Task DumpDoc(Stream outputStream, List<Episode> epList, Format format)
        {
            switch(format)
            {
                case Format.Json:
                    JsonSerializer.Serialize(outputStream, epList, new JsonSerializerOptions() { WriteIndented = true });
                    break;
                case Format.Rss:
                    SerializeToRss(outputStream, epList, false);
                    break;
                case Format.RssAudio:
                    SerializeToRss(outputStream, epList, true);
                    break;
            }
        }

        public static async Task<List<Episode>> GetEpisodeList(ILogger? logger = null)
        {
            using var client = new HttpClient();
            client.BaseAddress = new Uri("https://learn.microsoft.com");
            client.Timeout = TimeSpan.FromSeconds(30);
            return await GetEpisodeList(client, logger);
        }

        public static async Task<List<Episode>> GetEpisodeList(HttpClient client, ILogger? logger)
        {
            ArgumentNullException.ThrowIfNull(client);
            int pageNumber = 0;

            Dictionary<string, Episode> episodes = new Dictionary<string, Episode>();

            while (true)
            {
                string epUrl = String.Format(urlMain, pageNumber);
                logger?.LogInformation("Fetching {url}", epUrl);

                string jsonString = await client.GetStringAsync(epUrl);
                var jsonObject = JsonNode.Parse(jsonString);

                if (jsonObject is not JsonObject hierarchy || hierarchy["episodes"] is not JsonArray epArray)
                {
                    throw new InvalidDataException($"Episode list response on page {pageNumber} must contain an episodes array.");
                }
                if (epArray.Count == 0) break;

                StringBuilder batchEps = new StringBuilder();

                foreach (JsonNode? node in epArray)
                {
                    if (node is not JsonObject item) continue;
                    var ep = JsonSerializer.Deserialize<Episode>(item);
                    if (ep?.entryId == null) continue;

                    batchEps.Append(ep.entryId + ",");
                    if (!episodes.TryAdd(ep.entryId, ep))
                    {
                        logger?.LogWarning("Duplicate entryId {entryId} on page {page}, skipping", ep.entryId, pageNumber);
                    }
                }

                string epDetailsUrl = String.Format(urlBatch, batchEps.ToString().TrimEnd(','));
                logger?.LogInformation("Fetching details {url}", epDetailsUrl);
                string jsonDetailsString = await client.GetStringAsync(epDetailsUrl);

                var jsonDetailsObject = JsonNode.Parse(jsonDetailsString);
                if (jsonDetailsObject is not JsonArray detailsArray)
                {
                    throw new InvalidDataException($"Batch details response on page {pageNumber} must be an array.");
                }

                foreach (JsonNode? detailNode in detailsArray)
                {
                    if (detailNode is not JsonObject item) continue;
                    try
                    {
                        var entry = item["entry"];
                        if (entry == null) continue;

                        string? entryId = entry["id"]?.ToString();
                        if (entryId == null || !episodes.ContainsKey(entryId)) continue;

                        var publicVideo = entry["publicVideo"];
                        if (publicVideo == null) continue;

                        episodes[entryId].youTubeUrl = entry["youTubeUrl"]?.ToString() ?? "";
                        episodes[entryId].thumbnailUrl = UrlFixUp(publicVideo["thumbnailOtherSizes"]?["w800Url"]?.ToString());

                        episodes[entryId].audioUrl = UrlFixUp(publicVideo["audioUrl"]?.ToString());
                        episodes[entryId].lowQualityVideoUrl = UrlFixUp(publicVideo["lowQualityVideoUrl"]?.ToString());
                        episodes[entryId].mediumQualityVideoUrl = UrlFixUp(publicVideo["mediumQualityVideoUrl"]?.ToString());
                        episodes[entryId].highQualityVideoUrl = UrlFixUp(publicVideo["highQualityVideoUrl"]?.ToString());

                        var captions = publicVideo["captions"] as JsonArray;
                        if (captions != null)
                        {
                            episodes[entryId].captionsUrlEnUs = UrlFixUp(captions.FirstOrDefault(e => e?["language"]?.ToString() == "en-us")?["url"]?.ToString());
                            episodes[entryId].captionsUrlZhCn = UrlFixUp(captions.FirstOrDefault(e => e?["language"]?.ToString() == "zh-cn")?["url"]?.ToString());
                        }
                    }
                    catch (Exception ex)
                    {
                        logger?.LogWarning(ex, "Failed to parse details for an episode entry, skipping");
                    }
                }
                pageNumber++;
            }

            List<Episode> epList = episodes.Values.OrderByDescending(e => e.uploadDate).ToList<Episode>();

            if (epList.Count < MinExpectedEpisodes)
            {
                throw new InvalidOperationException(
                    $"Only got {epList.Count} episodes (expected at least {MinExpectedEpisodes}). " +
                    "API may be broken — refusing to overwrite production data.");
            }

            logger?.LogInformation("Fetched {count} episodes total", epList.Count);
            return epList;
        }

        private static void SerializeToRss(Stream outputStream, List<Episode> epList, bool audioOnly = false)
        {
            
            XNamespace xiTunesNS = iTunesNS;

            var feed = new SyndicationFeed(
                (audioOnly == true) ? showName + " (Audio)" : showName,
                Description,
                new Uri("https://learn.microsoft.com/en-us/shows/azure-friday/"),
                "FeedID",
                DateTime.Now);

            var xqiTunes = new XmlQualifiedName("itunes", "http://www.w3.org/2000/xmlns/");
            feed.AttributeExtensions.Add(xqiTunes, iTunesNS);

            var xqGooglePlay = new XmlQualifiedName("googleplay", "http://www.w3.org/2000/xmlns/");
            feed.AttributeExtensions.Add(xqGooglePlay, googlePlayNS);

            var scott = new SyndicationPerson(coauthorEmail1, coauthorName1, "https://hanselman.com");
            var rob = new SyndicationPerson(coauthorEmail2, coauthorName2, "https://www.azurefriday.com");
            feed.Authors.Add(scott);
            feed.Authors.Add(rob);
            feed.Contributors.Add(scott);
            feed.Contributors.Add(rob);

            feed.Copyright = new TextSyndicationContent("Copyright " + DateTime.Now.Year);

            feed.Generator = "Custom Azure Functions";
            feed.Id = "FeedID";
            feed.ImageUrl = new Uri("https://hanselstorage.blob.core.windows.net/output/AzureFridaySquareiTunes.png");

            feed.ElementExtensions.Add(new SyndicationElementExtension("author", googlePlayNS, coauthorName1));
            feed.ElementExtensions.Add(new SyndicationElementExtension("email", googlePlayNS, coauthorEmail1));

            feed.ElementExtensions.Add(new SyndicationElementExtension("author", iTunesNS, coauthorName1));

            feed.ElementExtensions.Add(new XElement(xiTunesNS + "image",
                  new XAttribute("href", "https://hanselstorage.blob.core.windows.net/output/AzureFridaySquareiTunes.png")
                        ).CreateReader());

            feed.ElementExtensions.Add(new SyndicationElementExtension("subtitle", iTunesNS, Subtitle));

            feed.ElementExtensions.Add(new XDocument(
                new XElement(xiTunesNS + "owner", new XAttribute(XNamespace.Xmlns + "itunes", xiTunesNS.NamespaceName),
                    new XElement(xiTunesNS + "name", new XAttribute(XNamespace.Xmlns + "itunes", xiTunesNS.NamespaceName), coauthorName1),
                    new XElement(xiTunesNS + "email", new XAttribute(XNamespace.Xmlns + "itunes", xiTunesNS.NamespaceName), coauthorEmail1))).CreateReader());

            feed.ElementExtensions.Add(new SyndicationElementExtension("explicit", iTunesNS, "no"));
            feed.ElementExtensions.Add(new SyndicationElementExtension("summary", iTunesNS, Description));

            feed.ElementExtensions.Add(new SyndicationElementExtension("type", iTunesNS, "episodic"));

            feed.ElementExtensions.Add(new XElement(xiTunesNS + "category",
                  new XAttribute("text", "Technology")
                        ).CreateReader());

            feed.ElementExtensions.Add("pubDate", "", DateTime.UtcNow.ToString("r"));

            //loop starts here
            List<SyndicationItem> items = new List<SyndicationItem>();

            foreach (var ep in epList)
            {
                var textContent = new TextSyndicationContent(ep.descriptionAsHtml);
                var item = new SyndicationItem(
                    ep.title,
                    textContent,
                    new Uri(ep.url),
                    new Uri(ep.url).ToString(),
                    ep.uploadDate);

                item.ElementExtensions.Add(new SyndicationElementExtension("summary", iTunesNS, ep.descriptionAsPlainText));
                item.ElementExtensions.Add(new SyndicationElementExtension("author", iTunesNS, coauthorName1 + ", " + coauthorName2));

                item.ElementExtensions.Add(new SyndicationElementExtension("episodeType", iTunesNS, "full"));

                SyndicationLink? enclosureLink = null;
                if (audioOnly)
                {
                    string audioFile = String.Empty;
                    if (!string.IsNullOrEmpty(ep.audioUrl)) audioFile = ep.audioUrl;

                    var podTracUri = AddPodTracLink(audioFile);
                    if (podTracUri != null)
                    {
                        enclosureLink = SyndicationLink.CreateMediaEnclosureLink(
                            podTracUri,
                            "audio/mp3",
                            0);
                    }
                }
                else //video feed
                {
                    string videoFile = String.Empty;
                    if (!string.IsNullOrEmpty(ep.lowQualityVideoUrl)) videoFile = ep.lowQualityVideoUrl;
                    if (!string.IsNullOrEmpty(ep.mediumQualityVideoUrl)) videoFile = ep.mediumQualityVideoUrl;
                    if (!string.IsNullOrEmpty(ep.highQualityVideoUrl)) videoFile = ep.highQualityVideoUrl;

                    var podTracUri = AddPodTracLink(videoFile);
                    if (podTracUri != null)
                    {
                        enclosureLink = SyndicationLink.CreateMediaEnclosureLink(
                            podTracUri,
                            "video/mp4",
                            0);
                    }
                }
                if (enclosureLink != null)
                    item.Links.Add(enclosureLink);

                //manual pubDate because iTunes hates "z"
                item.ElementExtensions.Add(new XElement("pubDate", ep.uploadDate.ToString("r")).CreateReader());
                items.Add(item);
            }

            feed.Items = items;

            feed.Language = "en-us";
            feed.LastUpdatedTime = DateTime.Now;

            SyndicationLink link = new SyndicationLink(new Uri(azureDocsShowUrl), "alternate", showName, "text/html", 7000);
            feed.Links.Add(link);
            SyndicationLink link2 = SyndicationLink.CreateSelfLink(new Uri("https://learn.microsoft.com/en-us/shows/azure-friday/"), "rss/application+xml");
            feed.Links.Add(link2);

            XmlWriter rssWriter = XmlWriter.Create(outputStream, new XmlWriterSettings() { Indent = true });
            Rss20FeedFormatter rssFormatter = new Rss20FeedFormatter(feed);
            rssFormatter.SerializeExtensionsAsAtom = false;

            rssFormatter.WriteTo(rssWriter);
            rssWriter.Close();
        }

        public static Uri? AddPodTracLink(string? url)
        {
            if (String.IsNullOrEmpty(url))
                return null;
            string fixedUrl = UrlFixUp(url);
            if (String.IsNullOrEmpty(fixedUrl))
                return null;
            Uri uri = new Uri(fixedUrl);
            Uri retUrl = new Uri("https://dts.podtrac.com/redirect.mp3/" + uri.Host + uri.PathAndQuery + uri.Fragment);
            return retUrl;
        }

        public static string UrlFixUp(string? url)
        {
            if (String.IsNullOrEmpty(url))
                return String.Empty;
            url = url.Replace(" ", "%20");
            if (Uri.IsWellFormedUriString(url, UriKind.Absolute))
                return new Uri(url).ToString();
            else
            {
                url = url.Replace("//","/");
                if (url.StartsWith("/video/media"))
                    return new Uri("https://learn.microsoft.com" + url).ToString();
                else
                    return new Uri("https://learn.microsoft.com/video/media" + url).ToString();
            }
        } 
    }

    public enum Format
    {
        Rss, RssAudio, Json
    }

    public record Episode
    {
        public string title { get; init; } = "";

        private string _url = "";
        public string url { get { return _url; } init { _url = "https://learn.microsoft.com" + value; } }
        public string description { get; init; } = "";

        public string descriptionAsPlainText { get { return Markdig.Markdown.ToPlainText(description); } }
        public string descriptionAsHtml { get { return Markdig.Markdown.ToHtml(description); } }
        public string entryId { get; init; } = "";
        public DateTime uploadDate { get; init; }
        public string youTubeUrl { get; set; } = "";
        public string thumbnailUrl { get; set; } = "";

        public string audioUrl { get; set; } = "";
        public string lowQualityVideoUrl { get; set; } = "";
        public string mediumQualityVideoUrl { get; set; } = "";
        public string highQualityVideoUrl { get; set; } = "";
        public string captionsUrlEnUs { get; set; } = "";
        public string captionsUrlZhCn { get; set; } = "";
    }

}
