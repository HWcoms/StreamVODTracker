using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VODTracker.Core;

public sealed record ParsedChapter(string Title, double StartSeconds, double EndSeconds);

public static class YouTubeChapterParser
{
    private static readonly Regex DescriptionChapter = new(
        @"^\s*(?<time>(?:\d{1,2}:)?\d{1,2}:\d{2})\s+(?<title>\S.*)$",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    public static IReadOnlyList<ParsedChapter> Parse(string html, double? durationSeconds = null)
    {
        using var initialData = TryReadJsonAssignment(html, "ytInitialData");
        if (initialData is { } data)
        {
            var fromPanel = Normalize(CollectEngagementPanelChapters(data.RootElement), durationSeconds);
            if (fromPanel.Count > 0) return fromPanel;
        }

        using var playerResponse = TryReadPlayerResponse(html);
        if (playerResponse is { } response)
        {
            var generated = new List<(double Start, string Title)>();
            CollectPlayerChapters(response.RootElement, generated);
            var normalized = Normalize(generated, durationSeconds);
            if (normalized.Count > 0) return normalized;

            var description = FindString(response.RootElement, "shortDescription");
            var fromDescription = ParseDescription(description, durationSeconds);
            if (fromDescription.Count > 0) return fromDescription;
        }

        return ParseDescription(html, durationSeconds);
    }

    private static JsonDocument? TryReadPlayerResponse(string html)
        => TryReadJsonAssignment(html, "ytInitialPlayerResponse", "playerResponse");

    private static JsonDocument? TryReadJsonAssignment(string html, params string[] variableNames)
    {
        foreach (var variableName in variableNames)
        {
            var markerIndex = html.IndexOf(variableName, StringComparison.Ordinal);
            if (markerIndex < 0) continue;
            var markerEnd = markerIndex + variableName.Length;
            var start = html.IndexOf('{', markerEnd);
            if (start < 0) continue;
            var depth = 0;
            var quoted = false;
            var escaped = false;
            for (var i = start; i < html.Length; i++)
            {
                var ch = html[i];
                if (quoted)
                {
                    if (escaped) escaped = false;
                    else if (ch == '\\') escaped = true;
                    else if (ch == '"') quoted = false;
                    continue;
                }
                if (ch == '"') quoted = true;
                else if (ch == '{') depth++;
                else if (ch == '}' && --depth == 0)
                {
                    try { return JsonDocument.Parse(html.AsMemory(start, i - start + 1)); }
                    catch (JsonException) { break; }
                }
            }
        }
        return null;
    }

    private static IEnumerable<(double Start, string Title)> CollectEngagementPanelChapters(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("panelIdentifier", out var identifier) &&
                identifier.ValueKind == JsonValueKind.String &&
                identifier.GetString() == "engagement-panel-macro-markers-description-chapters" &&
                element.TryGetProperty("content", out var panelContent) &&
                panelContent.TryGetProperty("macroMarkersListRenderer", out var markers) &&
                markers.TryGetProperty("contents", out var contents) && contents.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in contents.EnumerateArray())
                {
                    if (!item.TryGetProperty("macroMarkersListItemRenderer", out var chapter)) continue;
                    var title = TryReadTitle(chapter, out var chapterTitle) ? chapterTitle : null;
                    var time = chapter.TryGetProperty("timeDescription", out var timeDescription)
                        ? FindString(timeDescription, "simpleText") : null;
                    if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(time))
                    {
                        var seconds = ParseTimestamp(time.Trim());
                        if (seconds >= 0) yield return (seconds, title);
                    }
                }
            }

            foreach (var property in element.EnumerateObject())
                foreach (var chapter in CollectEngagementPanelChapters(property.Value)) yield return chapter;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                foreach (var chapter in CollectEngagementPanelChapters(item)) yield return chapter;
        }
    }

    private static void CollectPlayerChapters(JsonElement element, List<(double Start, string Title)> output)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryReadNumber(element, "timeRangeStartMillis", out var millis) &&
                TryReadTitle(element, out var title))
                output.Add((millis / 1000d, title));

            foreach (var property in element.EnumerateObject()) CollectPlayerChapters(property.Value, output);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) CollectPlayerChapters(item, output);
        }
    }

    private static bool TryReadTitle(JsonElement element, out string title)
    {
        title = "";
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var key in new[] { "chapterTitle", "title" })
        {
            if (!element.TryGetProperty(key, out var value)) continue;
            var text = FindString(value, "simpleText") ?? FindString(value, "text") ??
                       (value.ValueKind == JsonValueKind.String ? value.GetString() : null);
            if (!string.IsNullOrWhiteSpace(text)) { title = text.Trim(); return true; }
        }
        return false;
    }

    private static string? FindString(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
            foreach (var property in element.EnumerateObject())
                if (FindString(property.Value, propertyName) is { } found) return found;
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                if (FindString(item, propertyName) is { } found) return found;
        return null;
    }

    private static bool TryReadNumber(JsonElement element, string propertyName, out double number)
    {
        number = 0;
        return element.TryGetProperty(propertyName, out var value) &&
               (value.ValueKind == JsonValueKind.Number ? value.TryGetDouble(out number) :
                   value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number));
    }

    private static IReadOnlyList<ParsedChapter> ParseDescription(string? description, double? duration)
    {
        if (string.IsNullOrWhiteSpace(description)) return [];
        var starts = DescriptionChapter.Matches(description)
            .Select(match => (Start: ParseTimestamp(match.Groups["time"].Value), Title: match.Groups["title"].Value.Trim()))
            .Where(item => item.Start >= 0 && item.Title.Length > 0)
            .OrderBy(item => item.Start)
            .DistinctBy(item => item.Start)
            .ToList();
        if (starts.Count < 3 || starts[0].Start != 0 || starts.Zip(starts.Skip(1), (left, right) => right.Start - left.Start).Any(gap => gap < 10)) return [];
        return Normalize(starts, duration);
    }

    private static double ParseTimestamp(string timestamp)
    {
        var parts = timestamp.Split(':').Select(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : -1).ToArray();
        if (parts.Any(value => value < 0) || parts[^1] > 59) return -1;
        return parts.Length == 3 ? parts[0] * 3600d + parts[1] * 60d + parts[2] : parts[0] * 60d + parts[1];
    }

    private static IReadOnlyList<ParsedChapter> Normalize(IEnumerable<(double Start, string Title)> source, double? duration)
    {
        var starts = source.Where(item => double.IsFinite(item.Start) && item.Start >= 0 && !string.IsNullOrWhiteSpace(item.Title))
            .OrderBy(item => item.Start).DistinctBy(item => item.Start).ToArray();
        return starts.Select((item, index) => new ParsedChapter(item.Title.Trim(), item.Start,
            index + 1 < starts.Length ? starts[index + 1].Start : duration is > 0 ? duration.Value : item.Start)).ToArray();
    }
}
