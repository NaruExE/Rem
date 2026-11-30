using System.Collections.Concurrent;
using REM.Models;

namespace REM.Services;

/// <summary>
/// 5-stage lazy Context-Aware Spotify Mood Engine with early-stop screening,
/// configurable targets, auto-adapting per-mood tag/genre weights, and reserve swap buffer.
/// </summary>
public sealed class SpotifyMoodEngineService
{
    public static readonly IReadOnlyList<SpotifyMoodPresetDefinition> Presets =
    [
        new(
            Key: "uplift",
            Title: "Happy / Uplift",
            Subtitle: "Bright, carefree energy with zero breakup yearning",
            AccentHex: "#1DB954",
            DefaultValence: 0.85,
            DefaultEnergy: 0.75,
            DefaultMotivation: 0.40,
            DefaultFamiliarity: 0.45,
            DefaultGuardrail: SpotifyMoodGuardrailTier.NoHeartbreak,
            SeedTags: ["feel good", "upbeat", "happy", "funk", "dance", "party", "indie pop"]),
        new(
            Key: "motivational",
            Title: "Motivational / Grind",
            Subtitle: "Lock in, bounce back, turn pressure into fuel",
            AccentHex: "#F59E0B",
            DefaultValence: 0.58,
            DefaultEnergy: 0.82,
            DefaultMotivation: 0.95,
            DefaultFamiliarity: 0.45,
            DefaultGuardrail: SpotifyMoodGuardrailTier.NoHeartbreak,
            SeedTags: ["motivational", "inspirational", "hip-hop", "rap", "epic", "rock"]),
        new(
            Key: "gym",
            Title: "Gym / Hype",
            Subtitle: "Maximum drive — heavy hitters, beats, zero slow ballads",
            AccentHex: "#EF4444",
            DefaultValence: 0.35,
            DefaultEnergy: 0.96,
            DefaultMotivation: 0.88,
            DefaultFamiliarity: 0.40,
            DefaultGuardrail: SpotifyMoodGuardrailTier.NoHeartbreak,
            SeedTags: ["workout", "gym", "phonk", "hardstyle", "trap", "metal", "edm"]),
        new(
            Key: "chill",
            Title: "Chill / Reset",
            Subtitle: "Clean, relaxed grooves without heavy longing or heartbreak",
            AccentHex: "#38BDF8",
            DefaultValence: 0.40,
            DefaultEnergy: 0.28,
            DefaultMotivation: 0.22,
            DefaultFamiliarity: 0.45,
            DefaultGuardrail: SpotifyMoodGuardrailTier.NoHeartbreak,
            SeedTags: ["chill", "chillout", "lo-fi", "synthwave", "jazz", "ambient"]),
        new(
            Key: "focus",
            Title: "Focus / Deep Work",
            Subtitle: "Instrumental & low-distraction tracks built for flow state",
            AccentHex: "#A78BFA",
            DefaultValence: 0.20,
            DefaultEnergy: 0.42,
            DefaultMotivation: 0.60,
            DefaultFamiliarity: 0.35,
            DefaultGuardrail: SpotifyMoodGuardrailTier.StrictZeroHer,
            SeedTags: ["instrumental", "focus", "study", "lo-fi", "electronic", "soundtrack"]),
        new(
            Key: "sad",
            Title: "Sad / Vent",
            Subtitle: "Cathartic & reflective when you want to feel it out",
            AccentHex: "#64748B",
            DefaultValence: -0.75,
            DefaultEnergy: 0.30,
            DefaultMotivation: 0.05,
            DefaultFamiliarity: 0.50,
            DefaultGuardrail: SpotifyMoodGuardrailTier.Off,
            SeedTags: ["sad", "melancholy", "acoustic", "emo", "ballad"])
    ];

    private static readonly HashSet<string> SafeUnverifiedGenres = new(StringComparer.OrdinalIgnoreCase)
    {
        "phonk", "drift phonk", "hardstyle", "workout", "gym", "edm", "house", "techno",
        "electronic", "synthwave", "dance", "funk", "disco", "nu-disco", "party", "groove",
        "hip-hop", "rap", "trap", "metal", "lo-fi", "lofi", "ambient", "jazz",
        "classical", "soundtrack", "instrumental", "study", "focus"
    };

    private readonly DatabaseService _database;
    private readonly SpotifyWebApiService _webApi;
    private readonly LastFmService _lastFm;
    private readonly LrclibService _lrclib;
    private readonly SpotifyMoodOnnxService _onnx;
    private readonly ActionLogService _actionLog;

    public SpotifyMoodEngineService(
        DatabaseService database,
        SpotifyWebApiService webApi,
        LastFmService lastFm,
        LrclibService lrclib,
        SpotifyMoodOnnxService onnx,
        ActionLogService actionLog)
    {
        _database = database;
        _webApi = webApi;
        _lastFm = lastFm;
        _lrclib = lrclib;
        _onnx = onnx;
        _actionLog = actionLog;
    }

    public SpotifyMoodOnnxService Onnx => _onnx;

    public void UnloadOnnxSession() => _onnx.UnloadSession();

    public static SpotifyMoodPresetDefinition GetPreset(string moodKey) =>
        Presets.FirstOrDefault(p => string.Equals(p.Key, moodKey, StringComparison.OrdinalIgnoreCase)) ?? Presets[0];

    public async Task<SpotifyMoodUserConfig> GetEffectiveConfigAsync(
        string moodKey,
        CancellationToken ct = default)
    {
        var preset = GetPreset(moodKey);
        var saved = await _database.GetMoodConfigAsync(preset.Key, ct).ConfigureAwait(false);
        return saved ?? new SpotifyMoodUserConfig(
            preset.Key,
            preset.DefaultValence,
            preset.DefaultEnergy,
            preset.DefaultMotivation,
            preset.DefaultFamiliarity,
            preset.DefaultGuardrail);
    }

    public Task SaveConfigAsync(SpotifyMoodUserConfig config, CancellationToken ct = default) =>
        _database.SaveMoodConfigAsync(config, ct);

    public Task ResetMoodLearningAsync(string moodKey, CancellationToken ct = default) =>
        _database.ResetMoodLearningAndConfigAsync(GetPreset(moodKey).Key, ct);

    public async Task<SpotifyMoodGenerationResult> GenerateMoodMixAsync(
        string moodKey,
        SpotifyMoodGuardrailTier? guardrailOverride,
        string? customPrompt,
        bool excludeLikedSongs = false,
        int targetCount = 25,
        CancellationToken ct = default)
    {
        var preset = GetPreset(moodKey);
        var config = await GetEffectiveConfigAsync(preset.Key, ct).ConfigureAwait(false);
        var guardrail = guardrailOverride ?? config.Guardrail;

        var effectiveTarget = ApplyCustomPromptProjection(config, customPrompt, out var promptSeedTags);
        if (excludeLikedSongs)
        {
            effectiveTarget = effectiveTarget with
            {
                FamiliarityRatio = Math.Min(effectiveTarget.FamiliarityRatio, 0.25)
            };
        }

        // Stage 0: Exclusions, whitelists, tag weights, history
        var (excludedTracks, excludedArtists, boostedTracks, boostedArtists, allowedTracks) =
            await _database.GetMoodFeedbackSetsAsync(preset.Key, ct).ConfigureAwait(false);
        var tagWeights = await _database.GetMoodTagWeightsAsync(preset.Key, ct).ConfigureAwait(false);
        var (historyMap, maxSeq) = await _database.GetMoodHistoryAsync(preset.Key, ct).ConfigureAwait(false);

        var activeSeedTags = BuildWeightedSeedTags(preset, promptSeedTags, tagWeights, guardrail, effectiveTarget.TargetEnergy);

        // Stage 1: Taste-anchored + discovery candidate harvesting
        var candidates = await HarvestCandidatesAsync(
            activeSeedTags,
            effectiveTarget.FamiliarityRatio,
            guardrail,
            excludeLikedSongs,
            excludedTracks,
            excludedArtists,
            ct).ConfigureAwait(false);

        if (excludeLikedSongs && candidates.Count > 0 && !_webApi.IsRateLimited)
        {
            var likedMap = await _webApi.CheckTracksLikedBatchAsync(candidates.Select(c => c.Track.Uri), ct).ConfigureAwait(false);
            candidates = candidates
                .Where(c => !likedMap.TryGetValue(c.Track.Uri, out var liked) || !liked)
                .ToList();
        }

        // Stage 2: SQLite analysis cache lookup + instant title triage
        var seenUris = new HashSet<string>(candidates.Select(c => c.Track.Uri), StringComparer.Ordinal);
        var uris = candidates.Select(c => c.Track.Uri).ToList();
        var requiredVersion = _onnx.IsReadyForInference
            ? SpotifyMoodAnalyzer.OnnxAnalyzerVersion
            : SpotifyMoodAnalyzer.HeuristicAnalyzerVersion;
        var cachedAnalyses = await _database.GetMoodTrackAnalysisBatchAsync(
            uris, requiredVersion, ct).ConfigureAwait(false);

        var cachedPool = new List<(SpotifyTrackItem Track, SpotifyMoodTrackAnalysis Analysis, double TasteAffinity)>();
        var toScreen = new List<(SpotifyTrackItem Track, string[] HintTags, double TasteAffinity, double PreScore, bool IsAllowed)>();

        foreach (var cand in candidates)
        {
            var isAllowed = allowedTracks.Contains(cand.Track.Uri);
            if (!isAllowed &&
                guardrail != SpotifyMoodGuardrailTier.Off &&
                SpotifyMoodAnalyzer.IsBlatantBreakupTitle(cand.Track.Name))
            {
                continue;
            }

            if (cachedAnalyses.TryGetValue(cand.Track.Uri, out var cached))
            {
                if (isAllowed || PassesHardGuardrail(cached, guardrail))
                {
                    cachedPool.Add((cand.Track, cached, cand.TasteAffinity));
                }

                continue;
            }

            var preScore = EstimatePreScore(cand.Track, cand.HintTags, cand.TasteAffinity, activeSeedTags, tagWeights, boostedTracks, boostedArtists, historyMap, maxSeq);
            toScreen.Add((cand.Track, cand.HintTags, cand.TasteAffinity, preScore, isAllowed));
        }

        // Stage 3: Wave screening + automatic expansion wave when strict filters narrow the pool
        var orderedUncached = toScreen.OrderByDescending(x => x.PreScore).ToList();
        var screenedPool = new ConcurrentBag<(SpotifyTrackItem Track, SpotifyMoodTrackAnalysis Analysis, double TasteAffinity)>();
        var desiredVerifiedPool = targetCount + 8;
        var filteredCount = 0;
        var analyzedNowCount = 0;

        try
        {
            var (analyzedPrimary, filteredPrimary) = await ScreenCandidatesInWavesAsync(
                orderedUncached, cachedPool, screenedPool, guardrail,
                desiredVerifiedPool, maxBudget: 72, ct).ConfigureAwait(false);
            analyzedNowCount += analyzedPrimary;
            filteredCount += filteredPrimary;

            // Automatic Expansion Wave if too few tracks survived strict filtering or liked exclusion
            var minAcceptableCount = Math.Min(targetCount, 20);
            if (cachedPool.Count + screenedPool.Count < minAcceptableCount &&
                !_webApi.IsRateLimited &&
                !ct.IsCancellationRequested)
            {
                var expansionRaw = await FetchExpansionCandidatesAsync(
                    preset, effectiveTarget, guardrail, customPrompt,
                    seenUris, excludedTracks, excludedArtists, ct).ConfigureAwait(false);

                if (excludeLikedSongs && expansionRaw.Count > 0 && !_webApi.IsRateLimited)
                {
                    var expLikedMap = await _webApi.CheckTracksLikedBatchAsync(expansionRaw.Select(c => c.Track.Uri), ct).ConfigureAwait(false);
                    expansionRaw = expansionRaw
                        .Where(c => !expLikedMap.TryGetValue(c.Track.Uri, out var liked) || !liked)
                        .ToList();
                }

                if (expansionRaw.Count > 0)
                {
                    var expCached = await _database.GetMoodTrackAnalysisBatchAsync(
                        expansionRaw.Select(c => c.Track.Uri).ToList(), requiredVersion, ct).ConfigureAwait(false);
                    var expUncached = new List<(SpotifyTrackItem Track, string[] HintTags, double TasteAffinity, double PreScore, bool IsAllowed)>();

                    foreach (var cand in expansionRaw)
                    {
                        var isAllowed = allowedTracks.Contains(cand.Track.Uri);
                        if (!isAllowed &&
                            guardrail != SpotifyMoodGuardrailTier.Off &&
                            SpotifyMoodAnalyzer.IsBlatantBreakupTitle(cand.Track.Name))
                        {
                            continue;
                        }

                        if (expCached.TryGetValue(cand.Track.Uri, out var cached))
                        {
                            if (isAllowed || PassesHardGuardrail(cached, guardrail))
                            {
                                cachedPool.Add((cand.Track, cached, cand.TasteAffinity));
                            }

                            continue;
                        }

                        var preScore = EstimatePreScore(cand.Track, cand.HintTags, cand.TasteAffinity, activeSeedTags, tagWeights, boostedTracks, boostedArtists, historyMap, maxSeq);
                        expUncached.Add((cand.Track, cand.HintTags, cand.TasteAffinity, preScore, isAllowed));
                    }

                    var (analyzedExp, filteredExp) = await ScreenCandidatesInWavesAsync(
                        expUncached.OrderByDescending(x => x.PreScore).ToList(),
                        cachedPool, screenedPool, guardrail,
                        targetCount + 4, maxBudget: 30, ct).ConfigureAwait(false);
                    analyzedNowCount += analyzedExp;
                    filteredCount += filteredExp;
                }
            }
        }
        finally
        {
            // Keep 0 MB idle RAM by unloading the ONNX session right after screening completes.
            _onnx.UnloadSession();
        }

        var combined = cachedPool.Concat(screenedPool).ToList();

        // Stage 4: Score against mood centroid + user preferences + soft penalties + MMR diversity
        var scored = new List<(SpotifyTrackItem Track, SpotifyMoodTrackAnalysis Analysis, double Score)>(combined.Count);
        foreach (var (track, analysis, tasteAffinity) in combined)
        {
            var s = ComputeCompositeScore(
                track, analysis, tasteAffinity, effectiveTarget, guardrail,
                activeSeedTags, tagWeights, boostedTracks, boostedArtists, historyMap, maxSeq);
            scored.Add((track, analysis, s));
        }

        var mmrSelected = SelectWithMmrDiversity(scored, desiredVerifiedPool);
        var mainTracks = mmrSelected.Take(targetCount).Select(x => x.Track).ToList();
        var reserveTracks = mmrSelected.Skip(targetCount).Select(x => x.Track).ToList();

        var debugMap = new Dictionary<string, SpotifyMoodTrackDebugInfo>(StringComparer.Ordinal);
        foreach (var (track, analysis, score) in mmrSelected)
        {
            var tagDisplay = string.IsNullOrWhiteSpace(analysis.TopTagsCsv) ? "no tags" : analysis.TopTagsCsv;
            var instNote = analysis.IsInstrumental ? "INST · " : string.Empty;
            var onnxNote = analysis.AnalyzerVersion >= SpotifyMoodAnalyzer.OnnxAnalyzerVersion ? "ONNX · " : string.Empty;
            var allowNote = allowedTracks.Contains(track.Uri) ? "ALLOWED · " : string.Empty;
            var summary =
                $"{allowNote}{instNote}{onnxNote}V:{analysis.Valence:+0.00;-0.00;0.00} E:{analysis.Energy:0.00} M:{analysis.Motivation:0.00} · H:{analysis.HeartbreakRisk:0.00} R:{analysis.RomanceDensity:0.00} Rel:{analysis.FemalePronounDensity:0.00} (C:{analysis.Confidence:0.00}) · [{tagDisplay}]";

            debugMap[track.Uri] = new SpotifyMoodTrackDebugInfo(
                analysis.Valence,
                analysis.Energy,
                analysis.Motivation,
                analysis.HeartbreakRisk,
                analysis.RomanceDensity,
                analysis.FemalePronounDensity,
                analysis.Confidence,
                score,
                analysis.IsInstrumental,
                analysis.LanguageCode,
                tagDisplay,
                summary);
        }

        if (mainTracks.Count > 0)
        {
            await _database.RecordMoodHistoryBatchAsync(preset.Key, mainTracks.Select(t => t.Uri), maxSeq + 1, ct).ConfigureAwait(false);
        }

        var modeLabel = excludeLikedSongs ? "Discovery (Liked Hidden)" : "Taste Mix";
        var aiLabel = _onnx.IsReadyForInference ? "Offline AI" : "Heuristic v4";
        var statsSummary =
            $"{mainTracks.Count} tracks · {modeLabel} · {aiLabel} ({cachedPool.Count} cached, {analyzedNowCount} scanned, {filteredCount} filtered)";
        _actionLog.Log("Spotify", $"Mood '{preset.Title}' ({guardrail}): {statsSummary}");

        return new SpotifyMoodGenerationResult(
            preset.Key,
            guardrail,
            mainTracks,
            reserveTracks,
            debugMap,
            statsSummary);
    }

    public async Task RecordFeedbackAsync(
        string moodKey,
        SpotifyTrackItem track,
        string action,
        CancellationToken ct = default)
    {
        var preset = GetPreset(moodKey);
        switch (action)
        {
            case "exclude_mood":
                await _database.UpsertMoodFeedbackAsync(preset.Key, "track", track.Uri, "exclude", ct).ConfigureAwait(false);
                await ApplyTagLearningDeltaAsync(preset.Key, track.Uri, -0.18, ct).ConfigureAwait(false);
                break;

            case "exclude_global":
                await _database.UpsertMoodFeedbackAsync("*", "track", track.Uri, "exclude", ct).ConfigureAwait(false);
                break;

            case "exclude_artist_mood":
                var artistKey = GetPrimaryArtistName(track.Artists);
                if (!string.IsNullOrWhiteSpace(artistKey))
                {
                    await _database.UpsertMoodFeedbackAsync(preset.Key, "artist", artistKey, "exclude", ct).ConfigureAwait(false);
                }
                await ApplyTagLearningDeltaAsync(preset.Key, track.Uri, -0.14, ct).ConfigureAwait(false);
                break;

            case "boost_mood":
                await _database.UpsertMoodFeedbackAsync(preset.Key, "track", track.Uri, "boost", ct).ConfigureAwait(false);
                var boostArtist = GetPrimaryArtistName(track.Artists);
                if (!string.IsNullOrWhiteSpace(boostArtist))
                {
                    await _database.UpsertMoodFeedbackAsync(preset.Key, "artist", boostArtist, "boost", ct).ConfigureAwait(false);
                }

                await ApplyTagLearningDeltaAsync(preset.Key, track.Uri, +0.15, ct).ConfigureAwait(false);
                await NudgeMoodCentroidTowardTrackAsync(preset.Key, track.Uri, ct).ConfigureAwait(false);
                break;

            case "allow_mood":
                await _database.UpsertMoodFeedbackAsync(preset.Key, "track", track.Uri, "allow", ct).ConfigureAwait(false);
                await ApplyTagLearningDeltaAsync(preset.Key, track.Uri, +0.10, ct).ConfigureAwait(false);
                break;
        }
    }

    public async Task<(SpotifyTrackItem? Track, SpotifyMoodTrackDebugInfo? Debug, string ReportText)> TestSingleTrackAsync(
        string query,
        string moodKey,
        SpotifyMoodGuardrailTier activeGuardrail,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query) || !_webApi.IsConnected)
        {
            return (null, null, "Connect Spotify (PKCE) and enter a song title/artist to test.");
        }

        var hits = await _webApi.SearchTracksAsync(query.Trim(), 1, ct).ConfigureAwait(false);
        var track = hits.FirstOrDefault();
        if (track is null)
        {
            return (null, null, $"No Spotify track found for \"{query}\".");
        }

        var (analysis, tags, semantic, lyrics) = await AnalyzeAndPersistTrackCoreAsync(track, [], ct).ConfigureAwait(false);

        var config = await GetEffectiveConfigAsync(moodKey, ct).ConfigureAwait(false);
        var (_, _, _, _, allowedTracks) = await _database.GetMoodFeedbackSetsAsync(config.MoodKey, ct).ConfigureAwait(false);
        var isWhitelisted = allowedTracks.Contains(track.Uri);

        var tagWeights = await _database.GetMoodTagWeightsAsync(config.MoodKey, ct).ConfigureAwait(false);
        var seedTags = BuildWeightedSeedTags(GetPreset(config.MoodKey), [], tagWeights, activeGuardrail, config.TargetEnergy);
        var score = ComputeCompositeScore(
            track, analysis, 0.5, config, activeGuardrail,
            seedTags, tagWeights, [], [], [], 0);

        var verdictLines = Enum.GetValues<SpotifyMoodGuardrailTier>()
            .Select(tier => $"{tier}: {(isWhitelisted || PassesHardGuardrail(analysis, tier) ? "PASS" : "BLOCKED")}");

        var tagDisplay = tags.Count > 0 ? string.Join(", ", tags) : "none";
        var lyricsState = analysis.IsInstrumental
            ? "Instrumental"
            : (lyrics is null ? "Not found on LRCLIB" : $"Parsed ({analysis.LanguageCode})");
        var onnxLine = semantic is { UsedOnnx: true } s
            ? $"ONNX Semantic -> Hb:{s.Heartbreak:0.00}  Yr:{s.Yearning:0.00}  Rom:{s.Romance:0.00}  Grv:{s.GroovyPlayful:0.00}  Mot:{s.Motivation:0.00}  Hap:{s.HappyCarefree:0.00}  Clm:{s.CalmFocus:0.00}"
            : (_onnx.IsModelDownloaded && !_onnx.IsEnabled
                ? "ONNX Semantic -> Disabled (enable 'Use ONNX AI' checkbox above)"
                : "ONNX Semantic -> Inactive (click 'Download Semantic AI' above to enable)");
        var whitelistLine = isWhitelisted ? "\nWhitelist -> Always allowed in this mood (bypasses guardrail)" : string.Empty;

        var report =
            $"{track.Name} — {track.Artists}\n" +
            $"V={analysis.Valence:+0.00;-0.00;0.00}  E={analysis.Energy:0.00}  M={analysis.Motivation:0.00}  |  H={analysis.HeartbreakRisk:0.00}  R={analysis.RomanceDensity:0.00}  Rel={analysis.FemalePronounDensity:0.00}  Conf={analysis.Confidence:0.00}\n" +
            $"Lyrics: {lyricsState} | Tags: [{tagDisplay}] | Score ({config.MoodKey}): {score:0.00}\n" +
            $"{onnxLine}{whitelistLine}\n" +
            $"Guardrails -> {string.Join(" · ", verdictLines)}";

        var debug = new SpotifyMoodTrackDebugInfo(
            analysis.Valence, analysis.Energy, analysis.Motivation,
            analysis.HeartbreakRisk, analysis.RomanceDensity, analysis.FemalePronounDensity,
            analysis.Confidence, score, analysis.IsInstrumental, analysis.LanguageCode, tagDisplay, report, semantic);

        return (track, debug, report);
    }

    private async Task<(SpotifyMoodTrackAnalysis Analysis, List<string> Tags, SpotifyMoodSemanticScores? Semantic, LyricsResult? Lyrics)> AnalyzeAndPersistTrackCoreAsync(
        SpotifyTrackItem track,
        string[] hintTags,
        CancellationToken ct)
    {
        var tags = await FetchCascadedTagsAsync(track, ct).ConfigureAwait(false);
        foreach (var h in hintTags)
        {
            if (!tags.Contains(h, StringComparer.OrdinalIgnoreCase))
            {
                tags.Add(h.ToLowerInvariant());
            }
        }

        var durSec = (int)Math.Round(track.DurationMs / 1000.0);
        var lyrics = await _lrclib.GetLyricsForAnalysisAsync(track.Artists, track.Name, durSec, ct).ConfigureAwait(false);

        SpotifyMoodSemanticScores? semantic = null;
        if (_onnx.IsReadyForInference && lyrics is { IsInstrumental: false })
        {
            var prioritized = SpotifyMoodAnalyzer.BuildPrioritizedLinesForOnnx(lyrics);
            if (prioritized.Count > 0 && !IsPrimarilyNonLatinScript(prioritized))
            {
                semantic = _onnx.ScoreTrack(track.Name, tags, prioritized);
            }
        }

        var analysis = SpotifyMoodAnalyzer.Analyze(track, tags, lyrics, semantic);
        await _database.UpsertMoodTrackAnalysisAsync(analysis, ct).ConfigureAwait(false);
        return (analysis, tags, semantic, lyrics);
    }

    private static bool IsPrimarilyNonLatinScript(IReadOnlyList<string> lines)
    {
        int latin = 0, nonLatin = 0;
        foreach (var line in lines)
        {
            foreach (var ch in line)
            {
                if (!char.IsLetter(ch)) continue;
                if (ch <= '\u024F') latin++;
                else nonLatin++;
            }
        }

        return nonLatin > latin && nonLatin >= 12;
    }

    private async Task<List<string>> FetchCascadedTagsAsync(SpotifyTrackItem track, CancellationToken ct)
    {
        var primaryArtist = GetPrimaryArtistName(track.Artists);
        var tags = await _lastFm.GetTrackTopTagsAsync(primaryArtist, track.Name, ct).ConfigureAwait(false);
        if (tags.Count < 2 && !string.IsNullOrWhiteSpace(primaryArtist))
        {
            var artistTags = await _lastFm.GetArtistTopTagsAsync(primaryArtist, ct).ConfigureAwait(false);
            foreach (var at in artistTags)
            {
                var norm = at.Trim().ToLowerInvariant();
                if (!tags.Contains(norm, StringComparer.OrdinalIgnoreCase))
                {
                    tags.Add(norm);
                }
            }
        }

        return tags.Take(8).ToList();
    }

    private async Task<(int AnalyzedCount, int FilteredCount)> ScreenCandidatesInWavesAsync(
        List<(SpotifyTrackItem Track, string[] HintTags, double TasteAffinity, double PreScore, bool IsAllowed)> orderedUncached,
        List<(SpotifyTrackItem Track, SpotifyMoodTrackAnalysis Analysis, double TasteAffinity)> cachedPool,
        ConcurrentBag<(SpotifyTrackItem Track, SpotifyMoodTrackAnalysis Analysis, double TasteAffinity)> screenedPool,
        SpotifyMoodGuardrailTier guardrail,
        int desiredVerifiedPool,
        int maxBudget,
        CancellationToken ct)
    {
        const int waveSize = 8;
        var analyzed = 0;
        var filtered = 0;
        var capped = Math.Min(orderedUncached.Count, maxBudget);

        for (var offset = 0; offset < capped; offset += waveSize)
        {
            if (ct.IsCancellationRequested) break;
            if (cachedPool.Count + screenedPool.Count >= desiredVerifiedPool)
            {
                break;
            }

            var wave = orderedUncached.Skip(offset).Take(waveSize).ToList();
            using var gate = new SemaphoreSlim(4, 4);
            var waveTasks = wave.Select(async item =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ct.IsCancellationRequested) return;
                    var (analysis, _, _, _) = await AnalyzeAndPersistTrackCoreAsync(item.Track, item.HintTags, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref analyzed);
                    if (item.IsAllowed || PassesHardGuardrail(analysis, guardrail))
                    {
                        screenedPool.Add((item.Track, analysis, item.TasteAffinity));
                    }
                    else
                    {
                        Interlocked.Increment(ref filtered);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();

            await Task.WhenAll(waveTasks).ConfigureAwait(false);
        }

        return (analyzed, filtered);
    }

    private async Task<List<(SpotifyTrackItem Track, string[] HintTags, double TasteAffinity)>> FetchExpansionCandidatesAsync(
        SpotifyMoodPresetDefinition preset,
        SpotifyMoodUserConfig effectiveTarget,
        SpotifyMoodGuardrailTier guardrail,
        string? customPrompt,
        HashSet<string> seenUris,
        HashSet<string> excludedTracks,
        HashSet<string> excludedArtists,
        CancellationToken ct)
    {
        var queries = BuildBackupSearchQueries(preset, effectiveTarget, guardrail, customPrompt);
        var tasks = queries
            .Select(async q => (Query: q, Tracks: await _webApi.SearchTracksAsync(q, 10, ct).ConfigureAwait(false)))
            .ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var added = new List<(SpotifyTrackItem Track, string[] HintTags, double TasteAffinity)>();
        foreach (var tt in tasks)
        {
            var (q, tracks) = await tt;
            var hint = q.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? preset.SeedTags[0];
            foreach (var tr in tracks)
            {
                if (string.IsNullOrWhiteSpace(tr.Uri) ||
                    !seenUris.Add(tr.Uri) ||
                    excludedTracks.Contains(tr.Uri))
                {
                    continue;
                }

                var primary = GetPrimaryArtistName(tr.Artists);
                if (!string.IsNullOrWhiteSpace(primary) && excludedArtists.Contains(primary))
                {
                    continue;
                }

                added.Add((tr, [hint], 0.30));
            }
        }

        return added;
    }

    private static List<string> BuildBackupSearchQueries(
        SpotifyMoodPresetDefinition preset,
        SpotifyMoodUserConfig effectiveTarget,
        SpotifyMoodGuardrailTier guardrail,
        string? customPrompt)
    {
        var list = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(customPrompt))
        {
            list.Add(guardrail == SpotifyMoodGuardrailTier.InstrumentalOnly
                ? $"{customPrompt.Trim()} instrumental"
                : customPrompt.Trim());
        }

        if (guardrail == SpotifyMoodGuardrailTier.InstrumentalOnly)
        {
            if (effectiveTarget.TargetEnergy >= 0.70)
            {
                list.Add("phonk instrumental beat");
                list.Add("synthwave instrumental");
                list.Add("workout instrumental");
            }
            else
            {
                list.Add("lo-fi chill beats instrumental");
                list.Add("ambient focus instrumental");
                list.Add("soundtrack instrumental");
            }
        }
        else if (guardrail == SpotifyMoodGuardrailTier.StrictZeroHer)
        {
            if (effectiveTarget.TargetEnergy >= 0.70)
            {
                list.Add("phonk gym workout");
                list.Add("edm electronic instrumental");
                list.Add("motivational hip-hop");
            }
            else
            {
                list.Add("chill lo-fi instrumental");
                list.Add("synthwave ambient focus");
                list.Add("jazz study beats");
            }
        }
        else
        {
            list.Add(effectiveTarget.TargetValence >= 0.45 ? "upbeat feel good funk" : "chill electronic synthwave");
            list.Add(effectiveTarget.TargetEnergy >= 0.70 ? "gym workout hype beats" : "lo-fi chill groove");
            list.Add($"{preset.SeedTags.FirstOrDefault() ?? "music"} hits");
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
    }

    private async Task<List<(SpotifyTrackItem Track, string[] HintTags, double TasteAffinity)>> HarvestCandidatesAsync(
        List<(string Tag, double Weight)> weightedSeedTags,
        double familiarityRatio,
        SpotifyMoodGuardrailTier guardrail,
        bool excludeLikedSongs,
        HashSet<string> excludedTracks,
        HashSet<string> excludedArtists,
        CancellationToken ct)
    {
        var map = new Dictionary<string, (SpotifyTrackItem Track, HashSet<string> Tags, double Affinity)>(StringComparer.Ordinal);
        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(SpotifyTrackItem t, double affinity, IEnumerable<string>? tags = null)
        {
            if (string.IsNullOrWhiteSpace(t.Uri) || excludedTracks.Contains(t.Uri)) return;
            var primary = GetPrimaryArtistName(t.Artists);
            if (!string.IsNullOrWhiteSpace(primary) && excludedArtists.Contains(primary)) return;

            if (map.TryGetValue(t.Uri, out var existing))
            {
                if (tags is not null)
                {
                    foreach (var tg in tags) existing.Tags.Add(tg);
                }

                if (affinity > existing.Affinity)
                {
                    map[t.Uri] = (existing.Track, existing.Tags, affinity);
                }

                return;
            }

            if (!string.IsNullOrWhiteSpace(primary))
            {
                var curCount = artistCounts.TryGetValue(primary, out var c) ? c : 0;
                if (curCount >= 3) return;
                artistCounts[primary] = curCount + 1;
            }

            var tagSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (tags is not null)
            {
                foreach (var tg in tags) tagSet.Add(tg);
            }

            map[t.Uri] = (t, tagSet, affinity);
        }

        var topTask = _webApi.GetTopTracksAsync(20, ct, "medium_term");
        var recentTask = _webApi.GetRecentlyPlayedAsync(15, ct);
        var likedTask = excludeLikedSongs
            ? Task.FromResult<(List<SpotifyTrackItem> Tracks, int Total, bool HasMore)>(([], 0, false))
            : _webApi.GetLikedSongsPageAsync(0, 35, ct);
        var topArtistsTask = _webApi.GetTopArtistsAsync(8, "short_term", ct);

        await Task.WhenAll(topTask, recentTask, likedTask, topArtistsTask).ConfigureAwait(false);

        foreach (var t in await topTask) TryAdd(t, 0.90);
        foreach (var t in (await likedTask).Tracks) TryAdd(t, 0.85);
        foreach (var t in await recentTask) TryAdd(t, 0.70);

        var topArtists = await topArtistsTask;
        var topArtistNames = new HashSet<string>(topArtists.Select(a => a.Name), StringComparer.OrdinalIgnoreCase);

        // Fresh Last.fm discovery weighted by tag learning weights
        if (_lastFm.HasApiKey)
        {
            var topSeedTags = weightedSeedTags
                .Where(s => s.Weight > 0.15)
                .OrderByDescending(s => s.Weight + Random.Shared.NextDouble() * 0.25)
                .Take(5)
                .ToList();

            var tagTasks = topSeedTags
                .Select(async s => (s.Tag, Recs: await _lastFm.GetTagTopTracksAsync(s.Tag, 16, ct).ConfigureAwait(false)))
                .ToList();

            var artistSeedTarget = familiarityRatio < 0.75 && topArtists.Count > 0
                ? topArtists[Random.Shared.Next(Math.Min(4, topArtists.Count))].Name
                : null;
            var artistSeedTask = !string.IsNullOrWhiteSpace(artistSeedTarget)
                ? _lastFm.GetArtistRadioSeedsAsync(artistSeedTarget, 10, preferDeepCuts: false, ct)
                : Task.FromResult(new List<LastFmRecommendation>());

            await Task.WhenAll(tagTasks.Cast<Task>().Append(artistSeedTask)).ConfigureAwait(false);

            var toResolve = new List<(LastFmRecommendation Rec, string? HintTag)>();
            foreach (var tt in tagTasks)
            {
                var (tag, recs) = await tt;
                foreach (var r in recs) toResolve.Add((r, tag));
            }

            foreach (var r in await artistSeedTask) toResolve.Add((r, null));

            var networkLookups = 0;
            foreach (var (rec, hintTag) in toResolve)
            {
                if (ct.IsCancellationRequested || map.Count >= 160) break;
                var key = $"{rec.Artist.Trim().ToLowerInvariant()}::{rec.Title.Trim().ToLowerInvariant()}";
                var resolved = await _database.GetResolvedSpotifyTrackAsync(key, ct).ConfigureAwait(false);
                if (resolved is null && networkLookups < 28 && !_webApi.IsRateLimited)
                {
                    networkLookups++;
                    var matches = await _webApi.SearchTracksAsync($"{rec.Artist} {rec.Title}", 1, ct).ConfigureAwait(false);
                    resolved = matches.FirstOrDefault();
                    if (resolved is not null)
                    {
                        await _database.SaveResolvedSpotifyTrackAsync(key, resolved, ct).ConfigureAwait(false);
                    }
                }

                if (resolved is not null)
                {
                    var isFamiliarArtist = topArtistNames.Contains(GetPrimaryArtistName(resolved.Artists));
                    TryAdd(resolved, isFamiliarArtist ? 0.65 : 0.25, hintTag is not null ? [hintTag] : null);
                }
            }
        }

        // Direct Spotify Search supplementation when hiding liked tracks, missing Last.fm, or under strict guardrails
        if ((excludeLikedSongs || !_lastFm.HasApiKey || map.Count < 75) && !_webApi.IsRateLimited && !ct.IsCancellationRequested)
        {
            var directQueries = weightedSeedTags
                .Where(s => s.Weight > 0.2)
                .OrderByDescending(s => s.Weight + Random.Shared.NextDouble() * 0.2)
                .Select(s => guardrail == SpotifyMoodGuardrailTier.InstrumentalOnly && !s.Tag.Contains("instrumental", StringComparison.OrdinalIgnoreCase)
                    ? $"{s.Tag} instrumental"
                    : s.Tag)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();

            var searchTasks = directQueries
                .Select(async q => (Query: q, Tracks: await _webApi.SearchTracksAsync(q, 10, ct).ConfigureAwait(false)))
                .ToList();

            await Task.WhenAll(searchTasks).ConfigureAwait(false);
            foreach (var st in searchTasks)
            {
                var (q, tracks) = await st;
                var hint = q.Replace(" instrumental", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
                foreach (var tr in tracks)
                {
                    if (map.Count >= 160) break;
                    TryAdd(tr, 0.35, [hint]);
                }
            }
        }

        return map.Values.Select(v => (v.Track, v.Tags.ToArray(), v.Affinity)).ToList();
    }

    private static List<(string Tag, double Weight)> BuildWeightedSeedTags(
        SpotifyMoodPresetDefinition preset,
        List<string> promptSeedTags,
        Dictionary<string, double> tagWeights,
        SpotifyMoodGuardrailTier guardrail,
        double targetEnergy)
    {
        var combined = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in preset.SeedTags)
        {
            combined[st] = 1.0;
        }

        if (guardrail is SpotifyMoodGuardrailTier.StrictZeroHer or SpotifyMoodGuardrailTier.InstrumentalOnly)
        {
            var safeTags = targetEnergy >= 0.70
                ? new[] { "phonk", "workout", "edm", "electronic", "instrumental" }
                : new[] { "instrumental", "lo-fi", "synthwave", "electronic", "soundtrack" };
            var bonus = guardrail == SpotifyMoodGuardrailTier.InstrumentalOnly ? 1.35 : 0.90;
            foreach (var sg in safeTags)
            {
                combined[sg] = combined.TryGetValue(sg, out var existing) ? Math.Max(existing, bonus) : bonus;
            }
        }

        foreach (var pt in promptSeedTags)
        {
            combined[pt] = combined.TryGetValue(pt, out var existing) ? existing + 0.6 : 1.15;
        }

        foreach (var kvp in tagWeights)
        {
            if (combined.TryGetValue(kvp.Key, out var baseW))
            {
                combined[kvp.Key] = Math.Max(0.0, baseW + kvp.Value);
            }
            else if (kvp.Value > 0.15)
            {
                combined[kvp.Key] = kvp.Value;
            }
        }

        return combined.Select(k => (k.Key, k.Value)).ToList();
    }

    private static SpotifyMoodUserConfig ApplyCustomPromptProjection(
        SpotifyMoodUserConfig baseConfig,
        string? customPrompt,
        out List<string> extraSeedTags)
    {
        extraSeedTags = [];
        if (string.IsNullOrWhiteSpace(customPrompt))
        {
            return baseConfig;
        }

        var tokens = customPrompt.ToLowerInvariant().Split([' ', ',', '/', '-'], StringSplitOptions.RemoveEmptyEntries);
        var v = baseConfig.TargetValence;
        var e = baseConfig.TargetEnergy;
        var m = baseConfig.TargetMotivation;

        foreach (var t in tokens)
        {
            switch (t)
            {
                case "happy" or "upbeat" or "joy" or "sunshine":
                    v = Math.Min(1.0, v + 0.25);
                    extraSeedTags.Add("upbeat");
                    extraSeedTags.Add("feel good");
                    break;
                case "gym" or "hype" or "hard" or "intense" or "workout":
                    e = Math.Min(1.0, e + 0.25);
                    m = Math.Min(1.0, m + 0.20);
                    extraSeedTags.Add("workout");
                    break;
                case "grind" or "hustle" or "motivated" or "win":
                    m = Math.Min(1.0, m + 0.30);
                    extraSeedTags.Add("motivational");
                    break;
                case "chill" or "calm" or "night" or "drive" or "lofi":
                    e = Math.Max(0.15, e - 0.25);
                    extraSeedTags.Add(t == "lofi" ? "lo-fi" : "chill");
                    break;
                case "rap" or "hiphop" or "trap" or "phonk" or "rock" or "pop" or "funk" or "electronic" or "synthwave":
                    extraSeedTags.Add(t == "hiphop" ? "hip-hop" : t);
                    break;
            }
        }

        return baseConfig with { TargetValence = v, TargetEnergy = e, TargetMotivation = m };
    }

    public static bool PassesHardGuardrail(SpotifyMoodTrackAnalysis a, SpotifyMoodGuardrailTier tier)
    {
        switch (tier)
        {
            case SpotifyMoodGuardrailTier.Off:
                return true;

            case SpotifyMoodGuardrailTier.NoHeartbreak:
                if (a.IsInstrumental) return true;
                if (a.Confidence < 0.45)
                {
                    return HasSafeUnverifiedGenreTag(a.TopTagsCsv) &&
                           a.HeartbreakRisk < 0.20 &&
                           a.RomanceDensity < 0.25;
                }

                return a.HeartbreakRisk < 0.45;

            case SpotifyMoodGuardrailTier.NoRomance:
                if (a.IsInstrumental) return true;
                return a.Confidence >= 0.50 &&
                       a.HeartbreakRisk < 0.30 &&
                       a.RomanceDensity < 0.38;

            case SpotifyMoodGuardrailTier.StrictZeroHer:
                if (a.IsInstrumental) return a.Confidence >= 0.80;
                return a.Confidence >= 0.65 &&
                       a.HeartbreakRisk < 0.18 &&
                       a.RomanceDensity < 0.22 &&
                       a.FemalePronounDensity < 0.18;

            case SpotifyMoodGuardrailTier.InstrumentalOnly:
                return a.IsInstrumental && a.Confidence >= 0.85;

            default:
                return true;
        }
    }

    private static bool HasSafeUnverifiedGenreTag(string topTagsCsv)
    {
        if (string.IsNullOrWhiteSpace(topTagsCsv))
        {
            return false;
        }

        foreach (var rawTag in topTagsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (SafeUnverifiedGenres.Contains(rawTag))
            {
                return true;
            }
        }

        return false;
    }

    private static double EstimatePreScore(
        SpotifyTrackItem track,
        string[] hintTags,
        double tasteAffinity,
        List<(string Tag, double Weight)> activeSeedTags,
        Dictionary<string, double> tagWeights,
        HashSet<string> boostedTracks,
        HashSet<string> boostedArtists,
        Dictionary<string, (DateTime LastShownUtc, int Seq)> historyMap,
        int maxSeq)
    {
        var score = tasteAffinity * 0.4 + Random.Shared.NextDouble() * 0.15;
        var primary = GetPrimaryArtistName(track.Artists);
        if (boostedTracks.Contains(track.Uri)) score += 0.35;
        if (!string.IsNullOrWhiteSpace(primary) && boostedArtists.Contains(primary)) score += 0.20;

        foreach (var h in hintTags)
        {
            if (tagWeights.TryGetValue(h, out var delta)) score += delta * 0.5;
            if (activeSeedTags.Any(s => string.Equals(s.Tag, h, StringComparison.OrdinalIgnoreCase))) score += 0.25;
        }

        if (historyMap.TryGetValue(track.Uri, out var hist))
        {
            var seqDiff = maxSeq - hist.Seq;
            if (seqDiff <= 1) score -= 0.60;
            else if (seqDiff <= 4) score -= 0.30;
        }

        return score;
    }

    private static double ComputeCompositeScore(
        SpotifyTrackItem track,
        SpotifyMoodTrackAnalysis a,
        double tasteAffinity,
        SpotifyMoodUserConfig config,
        SpotifyMoodGuardrailTier guardrail,
        List<(string Tag, double Weight)> activeSeedTags,
        Dictionary<string, double> tagWeights,
        HashSet<string> boostedTracks,
        HashSet<string> boostedArtists,
        Dictionary<string, (DateTime LastShownUtc, int Seq)> historyMap,
        int maxSeq)
    {
        var dv = (a.Valence - config.TargetValence) * 0.5;
        var de = a.Energy - config.TargetEnergy;
        var dm = a.Motivation - config.TargetMotivation;
        var distSq = 1.2 * dv * dv + 1.0 * de * de + 1.1 * dm * dm;
        var moodSim = Math.Exp(-2.2 * distSq);

        var tagScore = 0.0;
        var trackTags = a.TagArray;
        foreach (var tg in trackTags)
        {
            if (activeSeedTags.Any(s => string.Equals(s.Tag, tg, StringComparison.OrdinalIgnoreCase) && s.Weight > 0.2))
            {
                tagScore += 0.25;
            }

            if (tagWeights.TryGetValue(tg, out var tw))
            {
                tagScore += tw * 0.35;
            }
        }

        var tasteComponent = tasteAffinity * config.FamiliarityRatio * 0.35;
        var feedback = 0.0;
        var primary = GetPrimaryArtistName(track.Artists);
        if (boostedTracks.Contains(track.Uri)) feedback += 0.28;
        if (!string.IsNullOrWhiteSpace(primary) && boostedArtists.Contains(primary)) feedback += 0.16;

        var freshnessPenalty = 0.0;
        if (historyMap.TryGetValue(track.Uri, out var hist))
        {
            var seqDiff = maxSeq - hist.Seq;
            if (seqDiff <= 1) freshnessPenalty = 0.65;
            else if (seqDiff <= 4) freshnessPenalty = 0.30;
            else if ((DateTime.UtcNow - hist.LastShownUtc).TotalHours < 48) freshnessPenalty = 0.15;
        }

        // Soft penalty for borderline risk instead of hard over-blocking
        var softRiskPenalty = guardrail switch
        {
            SpotifyMoodGuardrailTier.Off => 0.0,
            SpotifyMoodGuardrailTier.NoHeartbreak => a.HeartbreakRisk > 0.22 ? (a.HeartbreakRisk - 0.22) * 1.10 : 0.0,
            SpotifyMoodGuardrailTier.NoRomance => (a.HeartbreakRisk * 0.90) + (a.RomanceDensity > 0.20 ? (a.RomanceDensity - 0.20) * 0.95 : 0.0),
            _ => (a.HeartbreakRisk + a.RomanceDensity + a.FemalePronounDensity) * 0.60
        };

        // Low-confidence penalty for unindexed vocal tracks under protective guardrails
        if (guardrail != SpotifyMoodGuardrailTier.Off && a.Confidence < 0.50)
        {
            softRiskPenalty += 0.22;
        }

        return 0.52 * moodSim +
               Math.Clamp(tagScore, -0.45, 0.45) +
               tasteComponent +
               feedback -
               freshnessPenalty -
               softRiskPenalty +
               Random.Shared.NextDouble() * 0.03;
    }

    private static List<(SpotifyTrackItem Track, SpotifyMoodTrackAnalysis Analysis, double Score)> SelectWithMmrDiversity(
        List<(SpotifyTrackItem Track, SpotifyMoodTrackAnalysis Analysis, double Score)> pool,
        int limit)
    {
        var remaining = pool.OrderByDescending(x => x.Score).ToList();
        var selected = new List<(SpotifyTrackItem Track, SpotifyMoodTrackAnalysis Analysis, double Score)>(Math.Min(limit, remaining.Count));
        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        while (selected.Count < limit && remaining.Count > 0)
        {
            var bestIdx = -1;
            var bestMmr = double.NegativeInfinity;
            var lastArtist = selected.Count > 0 ? GetPrimaryArtistName(selected[^1].Track.Artists) : string.Empty;

            for (var i = 0; i < remaining.Count; i++)
            {
                var item = remaining[i];
                var artist = GetPrimaryArtistName(item.Track.Artists);
                var count = string.IsNullOrWhiteSpace(artist) ? 0 : (artistCounts.TryGetValue(artist, out var c) ? c : 0);
                if (count >= 2 && remaining.Count > limit - selected.Count)
                {
                    continue;
                }

                var diversityPenalty = 0.0;
                if (!string.IsNullOrWhiteSpace(artist))
                {
                    if (string.Equals(artist, lastArtist, StringComparison.OrdinalIgnoreCase))
                    {
                        diversityPenalty += 0.35;
                    }

                    diversityPenalty += count * 0.14;
                }

                var mmr = item.Score - diversityPenalty;
                if (mmr > bestMmr)
                {
                    bestMmr = mmr;
                    bestIdx = i;
                }
            }

            if (bestIdx < 0) bestIdx = 0;
            var chosen = remaining[bestIdx];
            remaining.RemoveAt(bestIdx);
            selected.Add(chosen);

            var chosenArtist = GetPrimaryArtistName(chosen.Track.Artists);
            if (!string.IsNullOrWhiteSpace(chosenArtist))
            {
                artistCounts[chosenArtist] = artistCounts.TryGetValue(chosenArtist, out var c) ? c + 1 : 1;
            }
        }

        return selected;
    }

    private async Task ApplyTagLearningDeltaAsync(
        string moodKey,
        string trackUri,
        double baseDelta,
        CancellationToken ct)
    {
        var batch = await _database.GetMoodTrackAnalysisBatchAsync([trackUri], SpotifyMoodAnalyzer.HeuristicAnalyzerVersion, ct).ConfigureAwait(false);
        if (!batch.TryGetValue(trackUri, out var analysis))
        {
            return;
        }

        var deltas = analysis.TagArray
            .Select(tg => (tg, baseDelta * SpotifyMoodAnalyzer.GetTagSpecificity(tg)))
            .ToList();
        await _database.AdjustMoodTagWeightsAsync(moodKey, deltas, ct).ConfigureAwait(false);
    }

    private async Task NudgeMoodCentroidTowardTrackAsync(
        string moodKey,
        string trackUri,
        CancellationToken ct)
    {
        var batch = await _database.GetMoodTrackAnalysisBatchAsync([trackUri], SpotifyMoodAnalyzer.HeuristicAnalyzerVersion, ct).ConfigureAwait(false);
        if (!batch.TryGetValue(trackUri, out var a))
        {
            return;
        }

        const double alpha = 0.08;
        var current = await GetEffectiveConfigAsync(moodKey, ct).ConfigureAwait(false);
        var updated = current with
        {
            TargetValence = Math.Clamp((1.0 - alpha) * current.TargetValence + alpha * a.Valence, -1.0, 1.0),
            TargetEnergy = Math.Clamp((1.0 - alpha) * current.TargetEnergy + alpha * a.Energy, 0.0, 1.0),
            TargetMotivation = Math.Clamp((1.0 - alpha) * current.TargetMotivation + alpha * a.Motivation, 0.0, 1.0)
        };
        await _database.SaveMoodConfigAsync(updated, ct).ConfigureAwait(false);
    }

    private static string GetPrimaryArtistName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return raw.Split(',')[0].Trim();
    }
}
