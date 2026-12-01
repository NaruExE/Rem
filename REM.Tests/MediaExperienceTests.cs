using Microsoft.Data.Sqlite;
using REM.Models;
using REM.Services;
using Xunit;

namespace REM.Tests;

public sealed class MediaExperienceTests
{
    private static QueuedMediaItem MakeTrack(string id, int durationSeconds = 180, string? thumb = null) =>
        new(
            EntryId: $"entry-{id}",
            VideoId: id,
            Title: $"Track {id}",
            Channel: $"Channel {id}",
            Url: $"https://www.youtube.com/watch?v={id}",
            ThumbnailUrl: thumb ?? $"https://i.ytimg.com/vi/{id}/mqdefault.jpg",
            Duration: TimeSpan.FromSeconds(durationSeconds),
            IsLive: false,
            SourceType: "YouTube");

    [Fact]
    public void MediaQueue_SetSingleAndEnqueue_MaintainsOrder()
    {
        var q = new MediaQueueController();
        var t1 = MakeTrack("v1");
        var t2 = MakeTrack("v2");
        var t3 = MakeTrack("v3");
        var t4 = MakeTrack("v4");

        q.SetSingleAndPlay(t1);
        Assert.Equal(1, q.Count);
        Assert.Equal(0, q.CurrentIndex);
        Assert.Equal(t1.VideoId, q.CurrentItem?.VideoId);

        q.EnqueueLast(t3);
        q.EnqueueNext(t2);
        q.EnqueueRangeLast([t4]);

        Assert.Equal(["v1", "v2", "v3", "v4"], q.Items.Select(x => x.VideoId).ToArray());
        Assert.Equal(0, q.CurrentIndex);
        Assert.Equal("v2", q.PeekNext()?.VideoId);
    }

    [Fact]
    public void MediaQueue_MoveAndRemove_KeepsCurrentItemAligned()
    {
        var q = new MediaQueueController();
        var items = new[] { MakeTrack("a"), MakeTrack("b"), MakeTrack("c"), MakeTrack("d") };
        q.PlayAll(items, shuffle: false, startIndex: 1);

        Assert.Equal("b", q.CurrentItem?.VideoId);

        Assert.True(q.MoveItem(1, 3));
        Assert.Equal(["a", "c", "d", "b"], q.Items.Select(x => x.VideoId).ToArray());
        Assert.Equal(3, q.CurrentIndex);
        Assert.Equal("b", q.CurrentItem?.VideoId);

        Assert.True(q.RemoveAt(0));
        Assert.Equal(["c", "d", "b"], q.Items.Select(x => x.VideoId).ToArray());
        Assert.Equal(2, q.CurrentIndex);
        Assert.Equal("b", q.CurrentItem?.VideoId);

        Assert.True(q.JumpToIndex(1) is not null);
        q.ClearUpNext();
        Assert.Equal(["c", "d"], q.Items.Select(x => x.VideoId).ToArray());
        Assert.Equal(1, q.CurrentIndex);

        q.ClearAll();
        Assert.Equal(0, q.Count);
        Assert.Equal(-1, q.CurrentIndex);
        Assert.Null(q.CurrentItem);
    }

    [Fact]
    public void MediaQueue_ShuffleAndRestore_PreservesActiveItemAndOriginalOrder()
    {
        var q = new MediaQueueController();
        var items = Enumerable.Range(1, 10).Select(i => MakeTrack($"t{i}")).ToArray();
        q.PlayAll(items, shuffle: false, startIndex: 3);

        Assert.Equal("t4", q.CurrentItem?.VideoId);
        Assert.True(q.ToggleShuffle());
        Assert.True(q.IsShuffled);
        Assert.Equal(0, q.CurrentIndex);
        Assert.Equal("t4", q.CurrentItem?.VideoId);
        Assert.Equal(10, q.Count);

        Assert.False(q.ToggleShuffle());
        Assert.False(q.IsShuffled);
        Assert.Equal(items.Select(x => x.VideoId), q.Items.Select(x => x.VideoId));
        Assert.Equal(3, q.CurrentIndex);
        Assert.Equal("t4", q.CurrentItem?.VideoId);
    }

    [Fact]
    public void MediaQueue_RepeatModes_AdvanceStepPrevAndSnapshot()
    {
        var q = new MediaQueueController();
        q.PlayAll([MakeTrack("x1"), MakeTrack("x2")], shuffle: false, startIndex: 0);

        Assert.Equal(MediaRepeatMode.Off, q.RepeatMode);
        Assert.Equal(MediaRepeatMode.All, q.CycleRepeatMode());
        Assert.Equal(MediaRepeatMode.One, q.CycleRepeatMode());
        Assert.Equal(MediaRepeatMode.Off, q.CycleRepeatMode());

        q.CycleRepeatMode();
        q.CycleRepeatMode();
        Assert.True(q.TryAdvanceNext(userInitiated: false, out var autoRepeat));
        Assert.Equal("x1", autoRepeat?.VideoId);
        Assert.Equal(0, q.CurrentIndex);

        Assert.True(q.TryAdvanceNext(userInitiated: true, out var userNext));
        Assert.Equal("x2", userNext?.VideoId);
        Assert.Equal(1, q.CurrentIndex);

        q.CycleRepeatMode();
        q.CycleRepeatMode();
        Assert.True(q.TryAdvanceNext(userInitiated: false, out var wrappedNext));
        Assert.Equal("x1", wrappedNext?.VideoId);
        Assert.Equal(0, q.CurrentIndex);

        Assert.True(q.TryStepPrevious(out var wrappedPrev));
        Assert.Equal("x2", wrappedPrev?.VideoId);
        Assert.Equal(1, q.CurrentIndex);

        q.CycleRepeatMode();
        q.CycleRepeatMode();
        Assert.False(q.TryAdvanceNext(userInitiated: false, out var endItem));
        Assert.Null(endItem);

        q.CycleRepeatMode();
        var snap = q.ExportSnapshot();
        var q2 = new MediaQueueController();
        q2.ImportSnapshot(snap.Items, snap.CurrentIndex, snap.IsShuffled, snap.RepeatMode);
        Assert.Equal(snap.Items.Select(x => x.VideoId), q2.Items.Select(x => x.VideoId));
        Assert.Equal(snap.CurrentIndex, q2.CurrentIndex);
        Assert.Equal(snap.IsShuffled, q2.IsShuffled);
        Assert.Equal(snap.RepeatMode, q2.RepeatMode);
    }

    [Fact]
    public void Database_MediaPlaylists_CrudReorderAndCascadeDelete()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"rem_playlist_test_{Guid.NewGuid():N}.db");
        try
        {
            var db = new DatabaseService(dbPath);
            db.Initialize();

            var profile = db.CreateProfile("Tester", null, "#58A6FF");
            var created = db.CreateMediaPlaylist(profile.Id, "Late Night Mix", "Chill tracks");
            Assert.True(created.Id > 0);
            Assert.Single(db.GetMediaPlaylists(profile.Id));
            Assert.Equal(0, db.GetMediaPlaylists(profile.Id)[0].ItemCount);

            var t1 = MakeTrack("p1", 120, "https://img/p1.jpg");
            var t2 = MakeTrack("p2", 240, "https://img/p2.jpg");
            var t3 = MakeTrack("p3", 90, "https://img/p3.jpg");
            db.AddMediaPlaylistItems(created.Id, [t1, t2, t3]);

            var playlists = db.GetMediaPlaylists(profile.Id);
            Assert.Single(playlists);
            Assert.Equal(3, playlists[0].ItemCount);
            Assert.Equal(450, playlists[0].TotalDurationSeconds);
            Assert.Equal("https://img/p1.jpg", playlists[0].CoverThumbnailUrl);

            var rows = db.GetMediaPlaylistItems(created.Id);
            Assert.Equal(["p1", "p2", "p3"], rows.Select(r => r.VideoId).ToArray());

            db.MoveMediaPlaylistItem(created.Id, rows[0].Id, +1);
            rows = db.GetMediaPlaylistItems(created.Id);
            Assert.Equal(["p2", "p1", "p3"], rows.Select(r => r.VideoId).ToArray());

            db.RenameMediaPlaylist(profile.Id, created.Id, "Night Drive");
            db.RemoveMediaPlaylistItem(created.Id, rows[1].Id);
            playlists = db.GetMediaPlaylists(profile.Id);
            Assert.Equal("Night Drive", playlists[0].Name);
            Assert.Equal(2, playlists[0].ItemCount);

            db.DeleteMediaPlaylist(profile.Id, created.Id);
            Assert.Empty(db.GetMediaPlaylists(profile.Id));
            Assert.Empty(db.GetMediaPlaylistItems(created.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public void Database_YouTubeWatchPosition_MigratesLegacySchemaAndRoundTrips()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"rem_watchpos_test_{Guid.NewGuid():N}.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE YouTubeWatchHistory (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        ProfileId INTEGER NOT NULL,
                        VideoId TEXT NOT NULL,
                        Title TEXT NOT NULL,
                        Channel TEXT NOT NULL,
                        DurationSeconds INTEGER NOT NULL DEFAULT 0,
                        Url TEXT NOT NULL,
                        ThumbnailUrl TEXT NULL,
                        WatchedAt TEXT NOT NULL,
                        UNIQUE(ProfileId, VideoId)
                    );
                    """;
                cmd.ExecuteNonQuery();
            }

            var db = new DatabaseService(dbPath);
            db.Initialize();

            var profile = db.CreateProfile("MigratedUser", null, "#58A6FF");
            var video = new YouTubeSearchItem("abc123", "Long Talk", "TalkChannel", TimeSpan.FromMinutes(30), "https://www.youtube.com/watch?v=abc123");
            db.RecordYouTubeWatchHistory(profile.Id, video);
            db.SaveYouTubeWatchPosition(profile.Id, "abc123", 412.5, 1800);

            var positions = db.GetYouTubeWatchPositions(profile.Id);
            Assert.True(positions.TryGetValue("abc123", out var entry));
            Assert.Equal(412.5, entry.PositionSeconds, precision: 2);
            Assert.Equal(1800, entry.DurationSeconds, precision: 2);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public void SponsorBlock_TryFindSegmentAt_MatchesInsideAndSkipsTailOrAlreadySkipped()
    {
        IReadOnlyList<SponsorBlockSegment> segments =
        [
            new(10.0, 25.0, "sponsor", "uuid-1"),
            new(60.0, 75.0, "outro", "uuid-2")
        ];
        var skipped = new HashSet<string>(StringComparer.Ordinal);

        Assert.False(SponsorBlockService.TryFindSegmentAt(segments, 9.9, skipped, out _));
        Assert.True(SponsorBlockService.TryFindSegmentAt(segments, 12.0, skipped, out var hit));
        Assert.Equal("uuid-1", hit?.Uuid);

        Assert.False(SponsorBlockService.TryFindSegmentAt(segments, 24.7, skipped, out _));

        skipped.Add("uuid-1");
        Assert.False(SponsorBlockService.TryFindSegmentAt(segments, 15.0, skipped, out _));
        Assert.True(SponsorBlockService.TryFindSegmentAt(segments, 65.0, skipped, out var secondHit));
        Assert.Equal("uuid-2", secondHit?.Uuid);
    }

    [Fact]
    public void AudioEqualizerPreset_AllPresetsAndLookup_AreValid()
    {
        Assert.Equal(7, AudioEqualizerPreset.AllPresets.Count);
        foreach (var preset in AudioEqualizerPreset.AllPresets)
        {
            Assert.Equal(10, preset.Bands10.Length);
        }

        Assert.Equal("Bass Boost", AudioEqualizerPreset.FindByKey("bass").Label);
        Assert.Equal("Flat", AudioEqualizerPreset.FindByKey("nonexistent").Label);
        Assert.Equal("Flat", AudioEqualizerPreset.FindByKey(null).Label);
    }

    [Fact]
    public void TwitchLiveStream_UptimeDisplay_FormatsStartedTimestamp()
    {
        var stream = new TwitchLiveStream(
            UserId: "1",
            UserLogin: "streamer",
            UserName: "Streamer",
            GameName: "Just Chatting",
            Title: "Coding",
            ViewerCount: 1500,
            Language: "en",
            ThumbnailUrl: null,
            StartedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-95));

        Assert.False(string.IsNullOrWhiteSpace(stream.UptimeDisplay));
        Assert.Contains("1h", stream.UptimeDisplay, StringComparison.Ordinal);
        Assert.Equal("1.5K viewers", stream.ViewersDisplay);
    }
}
