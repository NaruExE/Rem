using System.Collections.Concurrent;
using System.Text.Json;
using REM.Models;

namespace REM.Services;

public sealed class SponsorBlockService : IDisposable
{
    private const string CategoriesQuery = "categories=%5B%22sponsor%22%2C%22selfpromo%22%2C%22intro%22%2C%22outro%22%2C%22interaction%22%5D";

    private readonly ActionLogService _actionLog;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, IReadOnlyList<SponsorBlockSegment>> _cache = new(StringComparer.Ordinal);
    private bool _disposed;

    public SponsorBlockService(ActionLogService actionLog)
    {
        _actionLog = actionLog;
        _http = new HttpClient(new BandwidthCountingHandler())
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("REM/1.1");
    }

    public async Task<IReadOnlyList<SponsorBlockSegment>> GetSegmentsAsync(
        string? videoId,
        CancellationToken cancellationToken)
    {
        if (_disposed || string.IsNullOrWhiteSpace(videoId))
        {
            return [];
        }

        var id = videoId.Trim();
        if (_cache.TryGetValue(id, out var cached))
        {
            return cached;
        }

        try
        {
            var url = $"https://sponsor.ajay.app/api/skipSegments?videoID={Uri.EscapeDataString(id)}&{CategoriesQuery}";
            using var resp = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                CacheResult(id, []);
                return [];
            }

            if (!resp.IsSuccessStatusCode)
            {
                return [];
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                CacheResult(id, []);
                return [];
            }

            var list = new List<SponsorBlockSegment>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("segment", out var seg) ||
                    seg.ValueKind != JsonValueKind.Array ||
                    seg.GetArrayLength() < 2)
                {
                    continue;
                }

                var start = seg[0].GetDouble();
                var end = seg[1].GetDouble();
                if (end <= start + 0.5)
                {
                    continue;
                }

                var category = el.TryGetProperty("category", out var cat) ? cat.GetString() ?? "sponsor" : "sponsor";
                var uuid = el.TryGetProperty("UUID", out var u) ? u.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                list.Add(new SponsorBlockSegment(start, end, category, uuid));
            }

            list.Sort((a, b) => a.StartSeconds.CompareTo(b.StartSeconds));
            CacheResult(id, list);
            return list;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _actionLog.Log("SponsorBlock", $"Skipped lookup failed for '{id}': {ex.Message}");
            return [];
        }
    }

    public static bool TryFindSegmentAt(
        IReadOnlyList<SponsorBlockSegment> segments,
        double positionSeconds,
        ISet<string> skippedUuids,
        out SponsorBlockSegment? hit)
    {
        hit = null;
        if (segments.Count == 0 || positionSeconds < 0)
        {
            return false;
        }

        foreach (var seg in segments)
        {
            if (skippedUuids.Contains(seg.Uuid))
            {
                continue;
            }

            // 0.5s tail buffer or seek jitter makes it skip the same outro twice
            if (positionSeconds >= seg.StartSeconds && positionSeconds < seg.EndSeconds - 0.5)
            {
                hit = seg;
                return true;
            }
        }

        return false;
    }

    private void CacheResult(string videoId, IReadOnlyList<SponsorBlockSegment> segments)
    {
        if (_cache.Count >= 100)
        {
            _cache.Clear();
        }

        _cache[videoId] = segments;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _http.Dispose();
    }
}
