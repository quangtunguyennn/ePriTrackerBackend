using System.Net;
using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using Microsoft.Extensions.Configuration;
using GoogleYouTubeService = Google.Apis.YouTube.v3.YouTubeService;

namespace ePriTrackerBackend.Services.YouTube
{
    public interface IYouTubeService
    {
        Task<List<YouTubeVideoDto>> GetReviewVideosAsync(string productName, int maxResults = 3);
    }

    public class YouTubeService : IYouTubeService
    {
        private static int _missingKeyLogged;

        private readonly string _apiKey;
        private readonly ILogger<YouTubeService> _logger;

        // The key comes from User Secrets / the "YouTubeApiKey" environment variable; missing → no video reviews, the detail page still works
        public YouTubeService(IConfiguration configuration, ILogger<YouTubeService> logger = null)
        {
            _apiKey = configuration?[ePriTrackerBackend.Extensions.SecretsConfiguration.YouTubeApiKey];
            _logger = logger;
        }

        /// <summary>An API key is configured (otherwise every call returns an empty list).</summary>
        public bool IsConfigured => !string.IsNullOrWhiteSpace(_apiKey);

        public async Task<List<YouTubeVideoDto>> GetReviewVideosAsync(string productName, int maxResults = 3)
        {
            if (string.IsNullOrWhiteSpace(productName))
                return new List<YouTubeVideoDto>();

            if (string.IsNullOrWhiteSpace(_apiKey))
            {
                if (Interlocked.Exchange(ref _missingKeyLogged, 1) == 0)
                    _logger?.LogWarning("YouTubeApiKey is not configured (User Secrets / environment variable) – video reviews disabled.");
                return new List<YouTubeVideoDto>();
            }

            var googleYoutubeService = new GoogleYouTubeService(new BaseClientService.Initializer()
            {
                ApiKey = _apiKey,
                ApplicationName = GetType().ToString()
            });

            var searchListRequest = googleYoutubeService.Search.List("snippet");
            searchListRequest.Q = $"{productName} review đánh giá";
            searchListRequest.MaxResults = maxResults; // Exactly 3 videos
            searchListRequest.Type = "video";
            searchListRequest.RelevanceLanguage = "vi"; // Prefer Vietnamese videos for better relevance

            // 🚀 SPEED: request only the fields we need from the Google API to shrink the payload
            searchListRequest.Fields = "items(id/videoId,snippet(title,thumbnails/high/url))";

            var searchListResponse = await searchListRequest.ExecuteAsync();

            var videos = new List<YouTubeVideoDto>();
            if (searchListResponse.Items == null)
                return videos;

            foreach (var searchResult in searchListResponse.Items)
            {
                if (searchResult.Id?.VideoId == null) continue;

                videos.Add(new YouTubeVideoDto
                {
                    VideoId = searchResult.Id.VideoId,
                    Title = WebUtility.HtmlDecode(searchResult.Snippet.Title),
                    ThumbnailUrl = searchResult.Snippet.Thumbnails?.High?.Url
                });
            }

            return videos;
        }
    }
}