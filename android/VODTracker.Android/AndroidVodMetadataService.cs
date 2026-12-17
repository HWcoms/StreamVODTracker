using System.Globalization;
using System.Text.Json;
using VODTracker.Core;

namespace VODTracker.Android;

internal static class AndroidVodMetadataService
{
    private static readonly HttpClient ChzzkClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly HttpClient SoopClient = CreateSoopClient();
    private static readonly SemaphoreSlim ChapterLoadLimiter = new(3);
    private const string UserAgent = "Mozilla/5.0 (Linux; Android 15) AppleWebKit/537.36 Chrome/131.0.0.0 Mobile Safari/537.36";

    public static async Task<string> GetChaptersTextAsync(string platform, string? vodUrl, string? videoTitle = null, CancellationToken cancellationToken = default)
    {
        await ChapterLoadLimiter.WaitAsync(cancellationToken);
        try { return await GetChaptersTextCoreAsync(platform, vodUrl, videoTitle, cancellationToken); }
        finally { ChapterLoadLimiter.Release(); }
    }

    private static async Task<string> GetChaptersTextCoreAsync(string platform, string? vodUrl, string? videoTitle, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(vodUrl, UriKind.Absolute, out var uri)) return "챕터 정보가 없습니다.";
        try
        {
            string html;
            if (LibraryTransfer.NormalizePlatform(platform) == "SOOP")
            {
                var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var id = segments.LastOrDefault(segment => long.TryParse(segment, out _));
                if (id is null) return "챕터 정보가 없습니다.";
                var api = $"https://stbbs.sooplive.com/api/chapter/Controllers/ChapterListController.php?nTitleNo={Uri.EscapeDataString(id)}&szFileType=REVIEW";
                using var response = await SoopClient.GetAsync(api, cancellationToken);
                if (!response.IsSuccessStatusCode) return "챕터 정보를 불러오지 못했습니다.";
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return "챕터 정보가 없습니다.";
                var starts = data.EnumerateArray().Select(item => (
                        Seconds: item.TryGetProperty("time_sec", out var time) && time.TryGetDouble(out var seconds) ? seconds : -1,
                        Title: item.TryGetProperty("title", out var title) ? title.GetString()?.Trim() ?? string.Empty : string.Empty))
                    .Where(item => item.Seconds >= 0 && item.Title.Length > 0).OrderBy(item => item.Seconds).ToArray();
                if (starts.Length == 0) return "챕터 정보가 없습니다.";
                if (starts.Length == 1 && TitlesMatch(starts[0].Title, videoTitle)) return "챕터 정보가 없습니다.";
                var duration = await GetDurationSecondsAsync(platform, vodUrl, cancellationToken) ?? starts[^1].Seconds;
                return string.Join("\n", starts.Select((item, index) =>
                    $"{TimeSpan.FromSeconds(item.Seconds):hh\\:mm\\:ss}–{TimeSpan.FromSeconds(index + 1 < starts.Length ? starts[index + 1].Seconds : duration):hh\\:mm\\:ss}  {item.Title}"));
            }
            else
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.UserAgent.ParseAdd(UserAgent);
                using var response = await ChzzkClient.SendAsync(request, cancellationToken);
                html = await response.Content.ReadAsStringAsync(cancellationToken);
                if (IsYouTubeUrl(vodUrl))
                {
                    var duration = await GetDurationSecondsAsync(platform, vodUrl, cancellationToken);
                    var chapters = YouTubeChapterParser.Parse(html, duration);
                    return chapters.Count == 0 ? "챕터 정보가 없습니다." : string.Join("\n", chapters.Select(chapter =>
                        $"{FormatChapterTime(chapter.StartSeconds)}–{FormatChapterTime(chapter.EndSeconds)}  {chapter.Title}"));
                }
            }
            var result = System.Text.RegularExpressions.Regex.Matches(html, "(?<start>\\d{1,2}:\\d{2}(?::\\d{2})?)\\s+[-–~]?\\s*(?<title>[^\\r\\n<>]+)")
                .Select(match => $"{match.Groups["start"].Value}  {match.Groups["title"].Value.Trim()}").Distinct().ToArray();
            return result.Length == 0 ? "챕터 정보가 없습니다." : string.Join("\n", result);
        }
        catch (HttpRequestException) { return "챕터 정보를 불러오지 못했습니다."; }
        catch (OperationCanceledException) { return "챕터 정보를 불러오지 못했습니다."; }
        catch (JsonException) { return "챕터 정보를 불러오지 못했습니다."; }
    }

    private static bool TitlesMatch(string chapterTitle, string? videoTitle)
    {
        if (string.IsNullOrWhiteSpace(videoTitle)) return false;
        static string Normalize(string value) => new(value.Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        var chapter = Normalize(chapterTitle);
        return chapter.Length > 0 && chapter == Normalize(videoTitle);
    }

    public static Task<double?> GetDurationSecondsAsync(string platform, string? vodUrl, CancellationToken cancellationToken = default) =>
        IsYouTubeUrl(vodUrl)
            ? GetYouTubeDurationSecondsAsync(vodUrl, cancellationToken)
            : LibraryTransfer.NormalizePlatform(platform) == "SOOP"
                ? GetSoopDurationSecondsAsync(vodUrl, cancellationToken)
                : GetChzzkDurationSecondsAsync(vodUrl, cancellationToken);

    private static bool IsYouTubeUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase));

    private static async Task<double?> GetYouTubeDurationSecondsAsync(string? videoUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(videoUrl, UriKind.Absolute, out var uri)) return null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var videoId = uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase)
            ? segments.FirstOrDefault()
            : uri.Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2))
                .FirstOrDefault(pair => pair.Length == 2 && pair[0] == "v")?.ElementAtOrDefault(1)
              ?? (segments.Length > 1 && new[] { "shorts", "embed", "live" }.Contains(segments[0], StringComparer.OrdinalIgnoreCase) ? segments[1] : null);
        if (string.IsNullOrWhiteSpace(videoId)) return null;

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://www.youtube.com/watch?v={Uri.EscapeDataString(Uri.UnescapeDataString(videoId))}");
        request.Headers.UserAgent.ParseAdd(UserAgent);
        using var response = await SoopClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        var html = await response.Content.ReadAsStringAsync(cancellationToken);
        var match = System.Text.RegularExpressions.Regex.Match(html, "\\\"lengthSeconds\\\"\\s*:\\s*\\\"(?<seconds>\\d+)\\\"");
        return match.Success && double.TryParse(match.Groups["seconds"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? seconds : null;
    }

    private static async Task<double?> GetChzzkDurationSecondsAsync(string? vodUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(vodUrl, UriKind.Absolute, out var uri)) return null;
        var videoId = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrWhiteSpace(videoId)) return null;

        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.chzzk.naver.com/service/v2/videos/{Uri.EscapeDataString(videoId)}");
        request.Headers.UserAgent.ParseAdd(UserAgent);
        using var response = await ChzzkClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return json.RootElement.TryGetProperty("content", out var content)
            ? ReadSeconds(content, "duration", "videoDuration")
            : null;
    }

    private static async Task<double?> GetSoopDurationSecondsAsync(string? vodUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(vodUrl, UriKind.Absolute, out var uri)) return null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var playerIndex = Array.FindIndex(segments, segment => segment.Equals("player", StringComparison.OrdinalIgnoreCase));
        var vodId = playerIndex >= 0 && playerIndex + 1 < segments.Length && long.TryParse(segments[playerIndex + 1], out _)
            ? segments[playerIndex + 1]
            : segments.LastOrDefault(segment => long.TryParse(segment, out _));
        if (vodId is null) return null;

        foreach (var apiLevel in new[] { "10", "11" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.m.sooplive.com/station/video/a/view")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["nTitleNo"] = vodId,
                    ["nApiLevel"] = apiLevel,
                    ["nPlaylistIdx"] = "0"
                })
            };
            request.Headers.Referrer = uri;
            using var response = await SoopClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) continue;

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!json.RootElement.TryGetProperty("data", out var data)) continue;
            if (TryReadMilliseconds(data, "total_file_duration", out var totalMs)) return totalMs / 1000d;
            if (data.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                var fileTotalMs = files.EnumerateArray()
                    .Sum(file => TryReadMilliseconds(file, "duration", out var durationMs) ? durationMs : 0);
                if (fileTotalMs > 0) return fileTotalMs / 1000d;
            }
        }

        return null;
    }

    private static string FormatChapterTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return "00:00";
        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes}:{span.Seconds:00}";
    }

    private static HttpClient CreateSoopClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://vod.sooplive.com");
        return client;
    }

    private static double? ReadSeconds(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && number > 0) return number;
            if (value.ValueKind == JsonValueKind.String &&
                double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number) && number > 0)
                return number;
        }
        return null;
    }

    private static bool TryReadMilliseconds(JsonElement element, string name, out double milliseconds)
    {
        milliseconds = 0;
        if (!element.TryGetProperty(name, out var value)) return false;
        if (value.ValueKind == JsonValueKind.Number)
            return value.TryGetDouble(out milliseconds) && milliseconds > 0;
        return value.ValueKind == JsonValueKind.String &&
               double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out milliseconds) && milliseconds > 0;
    }
}
