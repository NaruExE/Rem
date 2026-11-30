using System.Text.RegularExpressions;
using REM.Models;

namespace REM.Services;

/// <summary>
/// Context-aware windowed semantic &amp; structural analyzer for Spotify tracks (v2/v3).
/// Never stores raw lyrics; distills lyrics, title, Last.fm tags, and optional ONNX embeddings into a 6-axis vector + Confidence.
/// </summary>
public static partial class SpotifyMoodAnalyzer
{
    public const int HeuristicAnalyzerVersion = 4;
    public const int OnnxAnalyzerVersion = 5;
    public const int CurrentAnalyzerVersion = OnnxAnalyzerVersion;

    private static readonly Dictionary<string, (double V, double E, double M, double H, double R, bool Inst)> TagPriors =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["happy"] = (0.85, 0.72, 0.35, 0.00, 0.05, false),
            ["feel good"] = (0.90, 0.75, 0.40, 0.00, 0.05, false),
            ["upbeat"] = (0.82, 0.80, 0.35, 0.00, 0.05, false),
            ["sunshine"] = (0.88, 0.68, 0.30, 0.00, 0.05, false),
            ["dance"] = (0.72, 0.88, 0.25, 0.02, 0.08, false),
            ["electropop"] = (0.68, 0.85, 0.25, 0.04, 0.08, false),
            ["pop"] = (0.45, 0.72, 0.20, 0.12, 0.22, false),
            ["funk"] = (0.75, 0.80, 0.30, 0.00, 0.12, false),
            ["disco"] = (0.78, 0.84, 0.25, 0.02, 0.12, false),
            ["nu-disco"] = (0.80, 0.85, 0.25, 0.00, 0.10, false),
            ["groove"] = (0.76, 0.80, 0.28, 0.00, 0.12, false),
            ["boogie"] = (0.80, 0.84, 0.25, 0.00, 0.10, false),
            ["michael jackson"] = (0.62, 0.82, 0.30, 0.04, 0.18, false),
            ["party"] = (0.80, 0.90, 0.20, 0.00, 0.10, false),
            ["indie pop"] = (0.55, 0.68, 0.25, 0.10, 0.20, false),
            ["alt-pop"] = (0.10, 0.55, 0.15, 0.25, 0.35, false),
            ["bedroom pop"] = (-0.35, 0.36, 0.05, 0.42, 0.55, false),
            ["hypnagogic pop"] = (-0.25, 0.42, 0.05, 0.38, 0.48, false),
            ["dream pop"] = (-0.22, 0.38, 0.08, 0.35, 0.45, false),
            ["shoegaze"] = (-0.35, 0.50, 0.08, 0.35, 0.32, false),
            ["slowcore"] = (-0.70, 0.18, 0.02, 0.62, 0.30, false),
            ["indie folk"] = (-0.28, 0.28, 0.08, 0.35, 0.38, false),
            ["folk"] = (-0.10, 0.32, 0.12, 0.22, 0.28, false),
            ["singer-songwriter"] = (-0.20, 0.32, 0.10, 0.32, 0.40, false),
            ["alternative r&b"] = (-0.15, 0.44, 0.10, 0.38, 0.65, false),
            ["motivational"] = (0.65, 0.82, 0.95, 0.00, 0.00, false),
            ["inspirational"] = (0.72, 0.72, 0.90, 0.00, 0.00, false),
            ["workout"] = (0.45, 0.94, 0.88, 0.00, 0.00, false),
            ["gym"] = (0.40, 0.95, 0.90, 0.00, 0.00, false),
            ["phonk"] = (0.18, 0.96, 0.72, 0.00, 0.00, false),
            ["drift phonk"] = (0.15, 0.98, 0.70, 0.00, 0.00, false),
            ["hardstyle"] = (0.25, 0.98, 0.75, 0.00, 0.00, false),
            ["hip-hop"] = (0.22, 0.78, 0.65, 0.05, 0.08, false),
            ["rap"] = (0.20, 0.80, 0.68, 0.05, 0.08, false),
            ["trap"] = (0.15, 0.84, 0.62, 0.06, 0.08, false),
            ["rock"] = (0.20, 0.80, 0.50, 0.12, 0.12, false),
            ["metal"] = (0.05, 0.95, 0.68, 0.08, 0.00, false),
            ["epic"] = (0.45, 0.86, 0.88, 0.00, 0.00, false),
            ["electronic"] = (0.35, 0.78, 0.42, 0.04, 0.05, false),
            ["synthwave"] = (0.28, 0.74, 0.45, 0.05, 0.05, false),
            ["edm"] = (0.62, 0.92, 0.35, 0.04, 0.10, false),
            ["house"] = (0.65, 0.86, 0.30, 0.04, 0.10, false),
            ["chill"] = (0.38, 0.26, 0.18, 0.05, 0.08, false),
            ["chillout"] = (0.40, 0.24, 0.18, 0.04, 0.06, false),
            ["lo-fi"] = (0.30, 0.22, 0.35, 0.04, 0.04, true),
            ["lofi"] = (0.30, 0.22, 0.35, 0.04, 0.04, true),
            ["ambient"] = (0.20, 0.16, 0.30, 0.02, 0.00, true),
            ["jazz"] = (0.40, 0.38, 0.22, 0.05, 0.10, false),
            ["instrumental"] = (0.20, 0.45, 0.52, 0.00, 0.00, true),
            ["study"] = (0.22, 0.30, 0.65, 0.00, 0.00, true),
            ["focus"] = (0.20, 0.38, 0.70, 0.00, 0.00, true),
            ["soundtrack"] = (0.18, 0.55, 0.58, 0.04, 0.00, true),
            ["classical"] = (0.25, 0.32, 0.45, 0.02, 0.00, true),
            ["sad"] = (-0.80, 0.28, 0.02, 0.72, 0.35, false),
            ["melancholy"] = (-0.72, 0.30, 0.04, 0.65, 0.30, false),
            ["melancholic"] = (-0.72, 0.30, 0.04, 0.65, 0.30, false),
            ["heartbreak"] = (-0.85, 0.35, 0.00, 0.95, 0.65, false),
            ["breakup"] = (-0.82, 0.42, 0.00, 0.95, 0.55, false),
            ["emo"] = (-0.70, 0.58, 0.08, 0.72, 0.35, false),
            ["ballad"] = (-0.38, 0.28, 0.05, 0.42, 0.62, false),
            ["acoustic"] = (-0.15, 0.28, 0.12, 0.22, 0.28, false),
            ["romantic"] = (0.35, 0.42, 0.05, 0.18, 0.88, false),
            ["love"] = (0.40, 0.48, 0.05, 0.18, 0.82, false),
            ["love song"] = (0.35, 0.42, 0.05, 0.20, 0.92, false),
            ["rnb"] = (0.12, 0.52, 0.15, 0.30, 0.62, false),
            ["soul"] = (0.20, 0.48, 0.18, 0.25, 0.50, false)
        };

    private static readonly HashSet<string> BroadUmbrellaTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "pop", "rock", "electronic", "music", "indie", "alternative",
        "male vocalists", "female vocalists", "2000s", "2010s", "2020s", "90s", "80s",
        "favorites", "awesome", "usa", "british", "american", "english"
    };

    private static readonly HashSet<string> GrooveTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "funk", "disco", "nu-disco", "dance", "party", "groove", "boogie",
        "electropop", "feel good", "upbeat", "happy", "house", "edm", "michael jackson"
    };

    private static readonly HashSet<string> MelancholicTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "sad", "melancholy", "melancholic", "heartbreak", "breakup", "emo",
        "ballad", "bedroom pop", "dream pop", "slowcore", "indie folk", "shoegaze"
    };

    private static readonly HashSet<string> FirstPersonTokens = new(StringComparer.Ordinal)
    {
        "i", "im", "ive", "id", "me", "my", "mine", "myself"
    };

    private static readonly HashSet<string> ClassP = new(StringComparer.Ordinal)
    {
        "you", "your", "youre", "she", "her", "hers", "he", "him", "his", "hes", "hed",
        "girl", "girlfriend", "woman", "boy", "boyfriend", "guy", "man", "partner",
        "baby", "babe", "darling", "ex", "exes", "lover", "us", "we"
    };

    private static readonly HashSet<string> ClassPartnerCore = new(StringComparer.Ordinal)
    {
        "she", "her", "hers", "shes", "shed",
        "he", "him", "his", "hes", "hed",
        "girlfriend", "boyfriend", "lover", "partner", "ex", "exes"
    };

    private static readonly HashSet<string> ClassPartnerGeneric = new(StringComparer.Ordinal)
    {
        "girl", "boy", "guy", "man", "woman"
    };

    private static readonly HashSet<string> ClassPartnerSubject = new(
        ClassPartnerCore.Concat(ClassPartnerGeneric),
        StringComparer.Ordinal);

    private static readonly HashSet<string> ClassL = new(StringComparer.Ordinal)
    {
        "miss", "missing", "missed", "missin", "left", "leave", "leaving", "leavin", "gone", "without",
        "broken", "broke", "cry", "crying", "cried", "cryin", "tears", "tear", "teardrops",
        "lonely", "alone", "ache", "aching", "heartache", "hurts", "hurt", "hurting", "hurtin",
        "pain", "empty", "forget", "forgotten", "forgetting", "forgive", "forgiving",
        "lose", "lost", "apart", "goodbye", "stay", "wait", "waiting", "waited", "waitin",
        "bleed", "bleeding", "drown", "drowning", "ghost", "regret", "heartbroken",
        "lied", "cheated", "cheating", "betrayed", "sleepless", "memories", "memory",
        "wreck", "shattered", "exes"
    };

    private static readonly HashSet<string> DeepVulnerabilityL = new(StringComparer.Ordinal)
    {
        "miss", "missing", "missed", "missin", "hurt", "hurts", "hurting", "hurtin",
        "cry", "crying", "cried", "cryin", "tears", "tear", "teardrops",
        "broken", "broke", "heartbroken", "wait", "waiting", "waited", "waitin",
        "empty", "pain", "ache", "aching", "heartache", "drown", "drowning",
        "without", "left", "gone", "lonely", "apart", "sleepless", "wreck", "shattered"
    };

    private static readonly HashSet<string> ClassA = new(StringComparer.Ordinal)
    {
        "love", "loving", "lovin", "loved", "kiss", "kissing", "kissed", "lips", "touch",
        "hold", "holding", "arms", "heart", "heartbeat", "heartbeats", "forever",
        "mine", "yours", "falling", "fallin", "belong", "adore", "crush", "obsessed",
        "desire", "romance", "girlfriend"
    };

    private static readonly HashSet<string> ClassD = new(StringComparer.Ordinal)
    {
        "grind", "hustle", "gym", "weights", "barbell", "win", "winning", "won", "champion", "trophy",
        "dream", "dreams", "work", "working", "focus", "empire", "rise", "rising", "stronger", "strong",
        "glory", "victory", "city", "team", "crew", "squad", "brother", "brothers", "mom", "mother",
        "family", "haters", "enemies", "fuel", "power", "scar", "scars", "battle", "stage", "mic",
        "throne", "money", "cash", "bag", "roof", "collapse", "success", "goal", "goals", "game", "life"
    };

    private static readonly HashSet<string> NostalgiaPastCues = new(StringComparer.Ordinal)
    {
        "used", "remember", "smoke", "window", "back", "find", "gone", "left", "memories", "memory"
    };

    private static readonly HashSet<string> LoveSafeObjects = new(StringComparer.Ordinal)
    {
        "record", "song", "beat", "music", "club", "night", "party", "vibe", "grind", "hustle",
        "city", "game", "life", "team", "family", "craft", "sound", "money", "crew", "work", "dance"
    };

    private static readonly HashSet<string> PartyCues = new(StringComparer.Ordinal)
    {
        "club", "dance", "dancefloor", "floor", "dj", "drink", "drinks", "record", "party",
        "crowd", "keys", "spotlight", "weekend", "disco", "groove", "boogie"
    };

    private static readonly HashSet<string> BoastCues = new(StringComparer.Ordinal)
    {
        "watching", "jealous", "spotlight", "flex", "crown", "throne", "vip", "boss", "king", "champ"
    };

    private static readonly HashSet<string> NegationTokens = new(StringComparer.Ordinal)
    {
        "not", "dont", "didnt", "wont", "cant", "never", "aint", "no", "over", "done"
    };

    private static readonly string[] Tier1BreakupPhrases =
    [
        "broke my heart", "broken heart", "miss you", "missing you", "without you",
        "come back to me", "get over you", "let you go", "left me", "fell out of love",
        "someone else", "with another", "used to love", "cant move on", "still think about you",
        "whyd you leave", "wish you were here", "without your touch", "dancing on my own",
        "breaking my heart", "need you back", "dont wanna let you go", "hurts me too"
    ];

    private static readonly string[] Tier1CrushPhrases =
    [
        "only looking at you", "got me where you want me", "cant take my eyes off",
        "crazy about you", "heart is beating", "fall in love with you", "want you to move",
        "i adore you"
    ];

    private static readonly string[] Tier1PiningPhrases =
    [
        "girl like you", "boy like you", "someone like you", "out of my league",
        "more than just a dream", "waited for a girl", "waiting for a girl", "wait for a girl",
        "waited for a boy", "waiting for a boy", "wait for a boy",
        "heartbeat racing", "heart is racing", "cant get you out of my head",
        "wish you were mine", "never let you go", "all i think about",
        "crazy for you", "fall for you", "falling for you", "in love with you",
        "think about her", "think about him", "dreaming of you", "dream about you",
        "want you back", "need you back", "used to love", "used to smoke",
        "my girl", "my boy", "find her", "left her", "find him", "left him", "remember when we",
        "in your arms", "in my arms", "tears that we", "tears we wasted",
        "me and you", "you and i", "wanna be your", "want to be your",
        "live a quiet life with you", "quiet life with you", "my favorite person",
        "favorite person", "could never lose", "more than a friend", "known you forever",
        "never feel alone", "just my type", "guy i like", "girl i like",
        "know that im loved", "showed im enough", "im so lucky",
        "love of my life", "soulmate"
    ];

    private static readonly string[] Tier1MotivationPhrases =
    [
        "miss the old days", "love the grind", "love the hustle", "pain is fuel",
        "make me stronger", "made me stronger", "till the roof comes off", "never give up",
        "rise up", "chase the dream"
    ];

    private static readonly string[] ArabicBreakupRoots =
    [
        "فراق", "وحشتني", "وحشني", "نسيت", "نسيان", "جرح", "جرحتني", "دموع", "دمعي",
        "غياب", "خيانة", "حنين", "بعدك", "ارجع", "رجعلي", "سبتني", "ضعت", "مكسور", "وجع", "هجر"
    ];

    private static readonly string[] ArabicRomanceRoots =
    [
        "حبيبي", "حبيبتي", "بحبك", "احبك", "غرام", "عشق", "قلبي", "عيونك", "يا عمري"
    ];

    private static readonly string[] ArabicMotivationRoots =
    [
        "حلم", "حلمي", "نجاح", "قوة", "طموحي", "شغلي", "انتصار", "بطل", "كمل", "تحدي", "عزيمة"
    ];

    private static readonly string[] MotifNocturnal = ["3 am", "3am", "2 am", "2am", "midnight", "cant sleep", "wide awake", "ceiling"];
    private static readonly string[] MotifDomestic = ["empty bed", "cold side", "two pillows", "empty room", "quiet house"];
    private static readonly string[] MotifDigital = ["text back", "voicemail", "no reply", "checking my phone", "wait by the phone"];
    private static readonly string[] MotifRelic = ["your sweater", "your jacket", "your perfume", "photograph", "picture on the wall", "like a ghost"];

    [GeneratedRegex(@"\[[^\]]*\]|\([^\)]*\)", RegexOptions.Compiled)]
    private static partial Regex BracketAnnotationRegex();

    [GeneratedRegex(@"[^\p{L}\p{N}\s']", RegexOptions.Compiled)]
    private static partial Regex PunctuationStripRegex();

    public static double GetTagSpecificity(string tag) =>
        BroadUmbrellaTags.Contains(tag.Trim()) ? 0.15 : 1.0;

    public static bool IsBlatantBreakupTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var lower = title.ToLowerInvariant();
        return lower.Contains("heartbreak", StringComparison.Ordinal) ||
               lower.Contains("breakup", StringComparison.Ordinal) ||
               lower.Contains("break up", StringComparison.Ordinal) ||
               lower.Contains("someone you loved", StringComparison.Ordinal) ||
               lower.Contains("miss you", StringComparison.Ordinal) ||
               lower.Contains("without you", StringComparison.Ordinal) ||
               lower.Contains("hurts me too", StringComparison.Ordinal) ||
               lower.Contains("broke my heart", StringComparison.Ordinal) ||
               lower.Contains("broken heart", StringComparison.Ordinal) ||
               lower.Contains("cant get over you", StringComparison.Ordinal) ||
               lower.Contains("can't get over you", StringComparison.Ordinal) ||
               lower.Contains("let you go", StringComparison.Ordinal) ||
               lower.Contains("still love you", StringComparison.Ordinal) ||
               lower.Contains("cry over you", StringComparison.Ordinal) ||
               lower.Contains("ex girlfriend", StringComparison.Ordinal) ||
               lower.Contains("my ex", StringComparison.Ordinal);
    }

    public static List<string> BuildPrioritizedLinesForOnnx(LyricsResult? lyrics)
    {
        var lines = ExtractCleanLines(lyrics);
        if (lines.Count == 0)
        {
            return [];
        }

        var freq = new Dictionary<string, (int Count, int FirstIdx, string Raw)>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Count; i++)
        {
            var norm = NormalizeForPhrase(lines[i]).Trim();
            if (norm.Length < 3) continue;

            if (freq.TryGetValue(norm, out var prev))
            {
                freq[norm] = (prev.Count + 1, prev.FirstIdx, prev.Raw);
            }
            else
            {
                freq[norm] = (1, i, lines[i]);
            }
        }

        var chorusFirst = freq.Values
            .Where(x => x.Count >= 2)
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.FirstIdx)
            .Select(x => x.Raw);

        var verseOrder = freq.Values
            .Where(x => x.Count == 1)
            .OrderBy(x => x.FirstIdx)
            .Select(x => x.Raw);

        return chorusFirst.Concat(verseOrder).Take(24).ToList();
    }

    public static (double Valence, double Energy, double Motivation, double Heartbreak, double Romance, bool HasInstrumentalTag) EstimateTagPriors(
        IReadOnlyList<string> tags)
    {
        if (tags.Count == 0)
        {
            return (0.15, 0.55, 0.25, 0.00, 0.05, false);
        }

        double sumW = 0;
        double sumV = 0, sumE = 0, sumM = 0;
        double maxH = 0, maxR = 0;
        var hasInst = false;

        foreach (var rawTag in tags)
        {
            var tag = rawTag.Trim().ToLowerInvariant();
            if (TagPriors.TryGetValue(tag, out var prior))
            {
                var w = GetTagSpecificity(tag);
                sumW += w;
                sumV += prior.V * w;
                sumE += prior.E * w;
                sumM += prior.M * w;
                if (prior.H > maxH) maxH = prior.H;
                if (prior.R > maxR) maxR = prior.R;
                if (prior.Inst) hasInst = true;
            }
            else if (tag.Contains("sad", StringComparison.Ordinal) ||
                     tag.Contains("breakup", StringComparison.Ordinal) ||
                     tag.Contains("heartbreak", StringComparison.Ordinal))
            {
                maxH = Math.Max(maxH, 0.70);
                sumV -= 0.50;
                sumW += 0.6;
            }
            else if (tag.Contains("instrumental", StringComparison.Ordinal))
            {
                hasInst = true;
            }
        }

        if (sumW <= 0.001)
        {
            return (0.15, 0.55, 0.25, maxH, maxR, hasInst);
        }

        return (
            Math.Clamp(sumV / sumW, -1.0, 1.0),
            Math.Clamp(sumE / sumW, 0.0, 1.0),
            Math.Clamp(sumM / sumW, 0.0, 1.0),
            maxH,
            maxR,
            hasInst);
    }

    public static SpotifyMoodTrackAnalysis Analyze(
        SpotifyTrackItem track,
        IReadOnlyList<string> tags,
        LyricsResult? lyrics,
        SpotifyMoodSemanticScores? semantic = null)
    {
        var (tagV, tagE, tagM, tagH, tagR, hasInstTag) = EstimateTagPriors(tags);
        var titleLower = track.Name.ToLowerInvariant();
        var isTitleInstrumental = titleLower.Contains("instrumental", StringComparison.Ordinal) ||
                                  titleLower.Contains("(beat)", StringComparison.Ordinal) ||
                                  titleLower.Contains("no vocals", StringComparison.Ordinal);

        var rawLines = ExtractCleanLines(lyrics);
        var tagsCsv = string.Join(",", tags.Take(6));

        // Analyze title explicitly (Bug 2 fix)
        var (hTitleBonus, rTitleBonus, pTitleBonus, titleVulnHits) = ScoreTitleSignals(track.Name);

        // Explicit instrumental fast path
        if ((lyrics?.IsInstrumental == true) ||
            isTitleInstrumental ||
            (rawLines.Count == 0 && hasInstTag && lyrics is not null))
        {
            return new SpotifyMoodTrackAnalysis(
                track.Uri,
                HeuristicAnalyzerVersion,
                "inst",
                IsInstrumental: true,
                Valence: Math.Clamp(tagV, -1.0, 1.0),
                Energy: Math.Clamp(tagE, 0.0, 1.0),
                Motivation: Math.Clamp(tagM, 0.0, 1.0),
                HeartbreakRisk: 0.0,
                RomanceDensity: 0.0,
                FemalePronounDensity: 0.0,
                Confidence: 0.95,
                TopTagsCsv: tagsCsv,
                AnalyzedAtUtc: DateTime.UtcNow);
        }

        // Unindexed vocal track fallback (no lyrics found)
        if (rawLines.Count == 0)
        {
            var tagConfidence = tags.Count >= 3 ? 0.32 : (tags.Count > 0 ? 0.24 : 0.15);
            var hUnk = Math.Clamp(Math.Max(tagH, hTitleBonus), 0.0, 1.0);
            var rUnk = Math.Clamp(Math.Max(tagR, rTitleBonus), 0.0, 1.0);
            var pUnk = Math.Clamp(pTitleBonus, 0.0, 1.0);

            return new SpotifyMoodTrackAnalysis(
                track.Uri,
                HeuristicAnalyzerVersion,
                "unk",
                IsInstrumental: false,
                Valence: Math.Clamp(tagV - 0.50 * hTitleBonus, -1.0, 1.0),
                Energy: Math.Clamp(tagE, 0.0, 1.0),
                Motivation: Math.Clamp(tagM, 0.0, 1.0),
                HeartbreakRisk: hUnk,
                RomanceDensity: rUnk,
                FemalePronounDensity: pUnk,
                Confidence: tagConfidence,
                TopTagsCsv: tagsCsv,
                AnalyzedAtUtc: DateTime.UtcNow);
        }

        var lang = DetectLanguage(rawLines);
        if (lang == "ar")
        {
            return AnalyzeArabic(track.Uri, rawLines, tagV, tagE, tagM, tagH, tagR, hTitleBonus, rTitleBonus, pTitleBonus, tagsCsv);
        }

        if (lang == "other")
        {
            return new SpotifyMoodTrackAnalysis(
                track.Uri,
                HeuristicAnalyzerVersion,
                "other",
                IsInstrumental: false,
                Valence: Math.Clamp(tagV, -1.0, 1.0),
                Energy: Math.Clamp(tagE, 0.0, 1.0),
                Motivation: Math.Clamp(tagM, 0.0, 1.0),
                HeartbreakRisk: Math.Clamp(Math.Max(tagH, hTitleBonus), 0.0, 1.0),
                RomanceDensity: Math.Clamp(Math.Max(tagR, rTitleBonus), 0.0, 1.0),
                FemalePronounDensity: Math.Clamp(pTitleBonus, 0.0, 1.0),
                Confidence: 0.25,
                TopTagsCsv: tagsCsv,
                AnalyzedAtUtc: DateTime.UtcNow);
        }

        // English / Latin structural + cross-line windowed analysis
        var lineTokens = rawLines.Select(Tokenize).Where(t => t.Length > 0).ToList();
        if (lineTokens.Count == 0)
        {
            return new SpotifyMoodTrackAnalysis(
                track.Uri, HeuristicAnalyzerVersion, "unk", false,
                tagV, tagE, tagM, Math.Max(tagH, hTitleBonus), Math.Max(tagR, rTitleBonus), pTitleBonus,
                0.20, tagsCsv, DateTime.UtcNow);
        }

        var weights = ComputeLineWeights(lineTokens);
        var wEff = Math.Max(16.0, weights.Sum());

        var partyDistinct = new HashSet<string>(StringComparer.Ordinal);
        var hasAnyP = false;
        var matchedMotifs = new HashSet<int>();

        foreach (var line in rawLines)
        {
            var normLine = NormalizeForPhrase(line);
            if (MotifNocturnal.Any(m => normLine.Contains(m, StringComparison.Ordinal))) matchedMotifs.Add(1);
            if (MotifDomestic.Any(m => normLine.Contains(m, StringComparison.Ordinal))) matchedMotifs.Add(2);
            if (MotifDigital.Any(m => normLine.Contains(m, StringComparison.Ordinal))) matchedMotifs.Add(3);
            if (MotifRelic.Any(m => normLine.Contains(m, StringComparison.Ordinal))) matchedMotifs.Add(4);
        }

        double hWeighted = 0, rWeighted = 0, pWeighted = 0, mWeighted = 0, vWeighted = 0;
        double vulnerableFirstPersonHits = titleVulnHits;
        double thirdPersonDramaHits = 0;

        for (var li = 0; li < lineTokens.Count; li++)
        {
            var tokens = lineTokens[li];
            var w = weights[li];
            var joined = string.Join(' ', tokens);
            var pairJoined = li + 1 < lineTokens.Count
                ? joined + " " + string.Join(' ', lineTokens[li + 1])
                : null;

            foreach (var tok in tokens)
            {
                if (PartyCues.Contains(tok)) partyDistinct.Add(tok);
                if (MatchesVocab(tok, ClassP)) hasAnyP = true;
            }

            // Build cross-line context window (up to 3 trailing tokens of prev line + current line + up to 3 leading tokens of next line)
            var (ctxTokens, lineOffset) = BuildCrossLineContext(lineTokens, li);
            var hasFirstPersonInCtx = ctxTokens.Any(FirstPersonTokens.Contains);

            double dh = 0, dr = 0, dp = 0, dm = 0, dv = 0;

            var hasTier1MotifPhrase = Tier1MotivationPhrases.Any(p => joined.Contains(p, StringComparison.Ordinal));
            if (hasTier1MotifPhrase)
            {
                dm += 0.55;
                dv += 0.35;
            }

            // Tier 1 breakup idioms (single-line or across line break)
            var lineTier1Breakup = Tier1BreakupPhrases.Any(p => joined.Contains(p, StringComparison.Ordinal));
            var crossTier1Breakup = !lineTier1Breakup && pairJoined is not null &&
                                    Tier1BreakupPhrases.Any(p => pairJoined.Contains(p, StringComparison.Ordinal));

            if (lineTier1Breakup || crossTier1Breakup)
            {
                var mult = lineTier1Breakup ? 1.0 : 0.75;
                var hasStrongD = tokens.Any(t => MatchesVocab(t, ClassD));
                if (hasStrongD && hasTier1MotifPhrase)
                {
                    dh += 0.20 * mult;
                    dm += 0.15 * mult;
                }
                else
                {
                    var negated = tokens.Any(NegationTokens.Contains);
                    dh += (negated ? 1.25 : 1.80) * mult;
                    if (negated) dv += 0.10;
                    vulnerableFirstPersonHits += w * mult;
                }
            }

            // Tier 1 crush/attraction idioms
            if (Tier1CrushPhrases.Any(p => joined.Contains(p, StringComparison.Ordinal)))
            {
                dr += 1.25;
                dv += 0.25;
            }

            // Tier 1 pining / devotion idioms (fixes Out of My League & Cigarettes out the Window)
            var linePining = Tier1PiningPhrases.Any(p => joined.Contains(p, StringComparison.Ordinal));
            var crossPining = !linePining && pairJoined is not null &&
                              Tier1PiningPhrases.Any(p => pairJoined.Contains(p, StringComparison.Ordinal));
            if (linePining || crossPining)
            {
                var mult = linePining ? 1.0 : 0.75;
                dr += 1.20 * mult;
                dh += 0.85 * mult;
                if (hasFirstPersonInCtx)
                {
                    vulnerableFirstPersonHits += w * 0.90 * mult;
                }
            }

            // Tier 2 token-level +-5 cross-line window binding
            for (var j = 0; j < tokens.Length; j++)
            {
                var tok = tokens[j];
                var ctxIdx = lineOffset + j;

                if (MatchesVocab(tok, ClassL))
                {
                    var hasDWin = HasInWindow(ctxTokens, ctxIdx, 5, ClassD);
                    var hasPartnerWin = HasInWindow(ctxTokens, ctxIdx, 5, ClassPartnerSubject);
                    var hasPWin = HasInWindow(ctxTokens, ctxIdx, 5, ClassP);
                    var hasPartyWin = HasInWindow(ctxTokens, ctxIdx, 5, PartyCues);

                    if ((tok is "alone" or "lonely") && IsThirdPersonNarrativeAlone(ctxTokens, ctxIdx))
                    {
                        // Narrative 3rd-person drama ("where she/he was all alone")
                        dh += 0.20;
                        thirdPersonDramaHits += w * 0.60;
                    }
                    else if (hasDWin && !hasPartnerWin && !HasRomanticVocativeInWindow(ctxTokens, ctxIdx, 5))
                    {
                        dm += 0.35;
                    }
                    else if (hasPartyWin && (tok is "lost" or "alone") && !hasPartnerWin)
                    {
                        // Club context ("lost my phone / keys" in Just Dance)
                        dv += 0.10;
                    }
                    else if (hasPWin || (MatchesVocab(tok, DeepVulnerabilityL) && HasInWindow(ctxTokens, ctxIdx, 4, FirstPersonTokens)))
                    {
                        var neg = HasNegationBefore(ctxTokens, ctxIdx, 4);
                        dh += neg ? 0.70 : 1.00;
                        if (hasPartnerWin) dp += 0.90;

                        var hasDeepVuln = MatchesVocab(tok, DeepVulnerabilityL);
                        var has1pWin = HasInWindow(ctxTokens, ctxIdx, 6, FirstPersonTokens);

                        if ((hasDeepVuln && has1pWin) || tok is "without" or "miss" or "missing" or "missed" or "hurts" or "hurt" or "hurting" or "waited" or "waiting")
                        {
                            vulnerableFirstPersonHits += w;
                        }
                        else if (hasPartnerWin && !hasDeepVuln)
                        {
                            thirdPersonDramaHits += w;
                        }
                    }
                    else
                    {
                        dh += 0.20;
                    }
                }
                else if (MatchesVocab(tok, ClassA))
                {
                    var isSafeObj = HasLoveSafeObjectAhead(ctxTokens, ctxIdx, 4) || HasInWindow(ctxTokens, ctxIdx, 4, ClassD);
                    if (isSafeObj)
                    {
                        if (HasInWindow(ctxTokens, ctxIdx, 4, ClassD)) dm += 0.25;
                        dv += 0.25;
                    }
                    else if (HasInWindow(ctxTokens, ctxIdx, 5, ClassP))
                    {
                        dr += 0.90;
                        if (HasInWindow(ctxTokens, ctxIdx, 5, ClassPartnerSubject))
                        {
                            dp += 0.65;
                            thirdPersonDramaHits += w * 0.45;
                        }
                    }
                }
                else if (MatchesVocab(tok, ClassPartnerSubject))
                {
                    // Gender-neutral partner/pronoun tracking without over-firing on casual generic slang
                    dp += MatchesVocab(tok, ClassPartnerCore) ? 0.35 : 0.18;

                    if (HasInWindow(ctxTokens, ctxIdx, 5, NostalgiaPastCues) ||
                        HasInWindow(ctxTokens, ctxIdx, 5, ClassL) ||
                        HasInWindow(ctxTokens, ctxIdx, 5, ClassA))
                    {
                        dp += 0.75;
                    }
                    else if (HasInWindow(ctxTokens, ctxIdx, 5, BoastCues) || HasInWindow(ctxTokens, ctxIdx, 5, ClassD))
                    {
                        dp += 0.45;
                    }
                }
                else if (MatchesVocab(tok, ClassD))
                {
                    dm += 0.22;
                }
            }

            hWeighted += w * dh;
            rWeighted += w * dr;
            pWeighted += w * dp;
            mWeighted += w * dm;
            vWeighted += w * dv;
        }

        var hDensity = hWeighted / wEff;
        var rDensity = rWeighted / wEff;
        var pDensity = pWeighted / wEff;
        var mDensity = mWeighted / wEff;
        var vShift = Math.Clamp(vWeighted / wEff, -0.35, 0.45);

        var hLyric = 1.0 - Math.Exp(-2.4 * hDensity);
        var rLyric = 1.0 - Math.Exp(-2.0 * rDensity);
        var pShe = Math.Clamp((1.0 - Math.Exp(-2.4 * pDensity)) + pTitleBonus * 0.5, 0.0, 1.0);
        var mLyric = 1.0 - Math.Exp(-2.2 * mDensity);

        // Indirect poetic absence cluster bonus (disabled if strong party/club song)
        if (partyDistinct.Count < 3 && matchedMotifs.Count >= 2 && hasAnyP)
        {
            hLyric = Math.Clamp(hLyric + 0.22 * (matchedMotifs.Count - 1), 0.0, 1.0);
        }

        var ruleH = tagH > 0.25
            ? Math.Max(hLyric, 0.85 * tagH + 0.15 * hLyric)
            : hLyric;
        ruleH = Math.Clamp(ruleH + hTitleBonus * (1.0 - 0.5 * ruleH), 0.0, 1.0);

        var ruleR = Math.Clamp(Math.Max(rLyric, 0.65 * tagR + 0.35 * rLyric), 0.0, 1.0);
        ruleR = Math.Clamp(Math.Max(ruleR, rTitleBonus), 0.0, 1.0);

        var finalM = Math.Clamp(Math.Max(mLyric, 0.55 * tagM + 0.45 * mLyric), 0.0, 1.0);
        var finalH = ruleH;
        var finalR = ruleR;
        var partyBoost = partyDistinct.Count >= 3 ? 0.25 : 0.0;
        var finalV = Math.Clamp(tagV + vShift + partyBoost - 0.55 * finalH, -1.0, 1.0);
        var analyzerVer = HeuristicAnalyzerVersion;
        var confidence = lineTokens.Count >= 8 ? 0.90 : 0.78;

        double sGrv = 0;
        if (semantic is { UsedOnnx: true })
        {
            analyzerVer = OnnxAnalyzerVersion;
            var sHb = CalibrateCosine(semantic.Heartbreak);
            var sYr = CalibrateCosine(semantic.Yearning);
            var sRom = CalibrateCosine(semantic.Romance);
            sGrv = CalibrateCosine(semantic.GroovyPlayful);
            var sMot = CalibrateCosine(semantic.Motivation);
            var sHap = CalibrateCosine(semantic.HappyCarefree);

            var semRiskRaw = Math.Clamp(Math.Max(sHb, 0.85 * sYr) - 0.28 * sGrv - 0.25 * sMot, 0.0, 1.0);
            finalH = Math.Clamp(0.55 * ruleH + 0.55 * semRiskRaw, 0.0, 1.0);
            if (ruleH > 0.62)
            {
                finalH = Math.Max(finalH, ruleH * 0.92);
            }

            finalR = Math.Clamp(Math.Max(ruleR, 0.45 * ruleR + 0.65 * Math.Max(sRom, 0.85 * sYr)), 0.0, 1.0);
            finalM = Math.Clamp(Math.Max(finalM, 0.50 * finalM + 0.55 * sMot), 0.0, 1.0);
            finalV = Math.Clamp(finalV + 0.25 * sHap + 0.18 * sGrv - 0.30 * sHb, -1.0, 1.0);
            confidence = lineTokens.Count >= 8 ? 0.94 : 0.86;
        }

        // Groove + 3rd-person narrative damping (protects groovy playful tracks like MJ's Chicago)
        var grooveTagScore = 0.0;
        var hasMelancholicTag = false;
        foreach (var rawTag in tags)
        {
            var tg = rawTag.Trim().ToLowerInvariant();
            if (GrooveTags.Contains(tg))
            {
                grooveTagScore += 0.28;
            }

            if (MelancholicTags.Contains(tg) ||
                tg.Contains("sad", StringComparison.Ordinal) ||
                tg.Contains("breakup", StringComparison.Ordinal) ||
                tg.Contains("heartbreak", StringComparison.Ordinal))
            {
                hasMelancholicTag = true;
            }
        }

        var grooveScore = Math.Min(0.75, grooveTagScore) +
                          (partyDistinct.Count >= 2 ? 0.25 : 0.0) +
                          (semantic is { UsedOnnx: true } ? 0.35 * sGrv : 0.0) +
                          (tagE >= 0.75 && tagV >= 0.40 ? 0.15 : 0.0);

        var vulnDensity = vulnerableFirstPersonHits / wEff;
        var isGrooveDamped = !hasMelancholicTag &&
                             grooveScore >= 0.50 &&
                             vulnDensity < 0.075 &&
                             hTitleBonus < 0.20;

        if (isGrooveDamped)
        {
            finalH = Math.Clamp(finalH * 0.52, 0.0, 1.0);
            if (thirdPersonDramaHits > 0 && finalV < 0.25)
            {
                finalV = Math.Clamp(finalV + 0.22, -1.0, 1.0);
            }
        }
        else if (!hasMelancholicTag &&
                 vulnDensity < 0.03 &&
                 hTitleBonus < 0.20 &&
                 ruleH < 0.35 &&
                 (grooveScore >= 0.30 || thirdPersonDramaHits > 0 || pShe >= 0.30))
        {
            // Narrative 3rd-person character stories without personal vulnerability (e.g. Ethan Gander - She)
            finalH = Math.Clamp(finalH * 0.72, 0.0, 1.0);
        }

        // Step E: Contrast / Irony Veto (Upbeat Heartbreak Trap)
        if (finalH > 0.30)
        {
            var slope = isGrooveDamped ? 1.0 : 1.65;
            finalV = Math.Min(finalV, 1.0 - slope * finalH);
        }

        return new SpotifyMoodTrackAnalysis(
            track.Uri,
            analyzerVer,
            lang,
            IsInstrumental: false,
            Valence: Math.Clamp(finalV, -1.0, 1.0),
            Energy: Math.Clamp(tagE, 0.0, 1.0),
            Motivation: Math.Clamp(finalM, 0.0, 1.0),
            HeartbreakRisk: Math.Clamp(finalH, 0.0, 1.0),
            RomanceDensity: Math.Clamp(finalR, 0.0, 1.0),
            FemalePronounDensity: Math.Clamp(pShe, 0.0, 1.0),
            Confidence: confidence,
            TopTagsCsv: tagsCsv,
            AnalyzedAtUtc: DateTime.UtcNow);
    }

    private static (double HBonus, double RBonus, double PBonus, double VulnHits) ScoreTitleSignals(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return (0.0, 0.0, 0.0, 0.0);
        }

        var normTitle = NormalizeForPhrase(title);
        var tokens = Tokenize(title);
        double h = 0, r = 0, p = 0, vuln = 0;

        if (Tier1BreakupPhrases.Any(ph => normTitle.Contains(ph, StringComparison.Ordinal)))
        {
            h = Math.Max(h, 0.42);
            vuln += 2.0;
        }

        if (Tier1PiningPhrases.Any(ph => normTitle.Contains(ph, StringComparison.Ordinal)))
        {
            h = Math.Max(h, 0.32);
            r = Math.Max(r, 0.38);
            vuln += 1.5;
        }

        var hasTitleL = tokens.Any(t => MatchesVocab(t, ClassL));
        var hasTitlePOr1p = tokens.Any(t => MatchesVocab(t, ClassP) || FirstPersonTokens.Contains(t));
        if (hasTitleL && hasTitlePOr1p)
        {
            h = Math.Max(h, 0.38);
            vuln += 2.0;
        }

        if (tokens.Any(t => MatchesVocab(t, ClassPartnerCore)))
        {
            p = Math.Max(p, 0.22);
        }

        return (h, r, p, vuln);
    }

    private static (string[] CtxTokens, int LineOffset) BuildCrossLineContext(List<string[]> lines, int index)
    {
        var cur = lines[index];
        var prev = index > 0 ? lines[index - 1] : [];
        var next = index + 1 < lines.Count ? lines[index + 1] : [];

        var prevTake = Math.Min(3, prev.Length);
        var nextTake = Math.Min(3, next.Length);
        var ctx = new string[prevTake + cur.Length + nextTake];

        if (prevTake > 0)
        {
            Array.Copy(prev, prev.Length - prevTake, ctx, 0, prevTake);
        }

        Array.Copy(cur, 0, ctx, prevTake, cur.Length);

        if (nextTake > 0)
        {
            Array.Copy(next, 0, ctx, prevTake + cur.Length, nextTake);
        }

        return (ctx, prevTake);
    }

    private static bool IsThirdPersonNarrativeAlone(string[] ctxTokens, int center)
    {
        var has1pBefore = false;
        var start = Math.Max(0, center - 3);
        var sawBe = false;
        var sawThirdPerson = false;

        for (var i = center - 1; i >= start; i--)
        {
            var t = ctxTokens[i];
            if (FirstPersonTokens.Contains(t))
            {
                has1pBefore = true;
                break;
            }

            if (t is "was" or "is" or "shes" or "hes")
            {
                sawBe = true;
            }

            if (t is "she" or "shes" or "he" or "hes")
            {
                sawThirdPerson = true;
            }
        }

        return !has1pBefore && sawThirdPerson && sawBe;
    }

    private static double CalibrateCosine(double sim, double floor = 0.22, double ceil = 0.50) =>
        Math.Clamp((sim - floor) / (ceil - floor), 0.0, 1.0);

    private static bool MatchesVocab(string token, HashSet<string> vocab)
    {
        if (vocab.Contains(token))
        {
            return true;
        }

        if (token.Length < 5)
        {
            return false;
        }

        if (token.EndsWith("ing", StringComparison.Ordinal))
        {
            var stem = token[..^3];
            if (stem.Length >= 3 && (vocab.Contains(stem) || vocab.Contains(stem + "e")))
            {
                return true;
            }
        }
        else if (token.EndsWith("ed", StringComparison.Ordinal))
        {
            var stem = token[..^2];
            var stemE = token[..^1];
            if ((stem.Length >= 3 && vocab.Contains(stem)) || vocab.Contains(stemE))
            {
                return true;
            }
        }
        else if (token.EndsWith("es", StringComparison.Ordinal))
        {
            var stem = token[..^2];
            if (stem.Length >= 3 && vocab.Contains(stem))
            {
                return true;
            }
        }
        else if (token.EndsWith("s", StringComparison.Ordinal))
        {
            var stem = token[..^1];
            if (stem.Length >= 3 && vocab.Contains(stem))
            {
                return true;
            }
        }

        return false;
    }

    private static SpotifyMoodTrackAnalysis AnalyzeArabic(
        string uri,
        List<string> lines,
        double tagV,
        double tagE,
        double tagM,
        double tagH,
        double tagR,
        double hTitleBonus,
        double rTitleBonus,
        double pTitleBonus,
        string tagsCsv)
    {
        var wEff = Math.Max(12.0, (double)lines.Count);
        double hHits = 0, rHits = 0, mHits = 0;

        foreach (var line in lines)
        {
            var hasMot = ArabicMotivationRoots.Any(root => line.Contains(root, StringComparison.Ordinal));
            var hasHb = ArabicBreakupRoots.Any(root => line.Contains(root, StringComparison.Ordinal));
            var hasRom = ArabicRomanceRoots.Any(root => line.Contains(root, StringComparison.Ordinal));

            if (hasMot) mHits += 1.0;
            if (hasHb) hHits += hasMot ? 0.35 : 1.0;
            if (hasRom) rHits += 1.0;
        }

        var h = Math.Clamp(Math.Max(1.0 - Math.Exp(-2.4 * (hHits / wEff)), Math.Max(tagH, hTitleBonus)), 0.0, 1.0);
        var r = Math.Clamp(Math.Max(1.0 - Math.Exp(-2.0 * (rHits / wEff)), Math.Max(tagR, rTitleBonus)), 0.0, 1.0);
        var m = Math.Clamp(Math.Max(1.0 - Math.Exp(-2.2 * (mHits / wEff)), tagM), 0.0, 1.0);
        var v = Math.Clamp(tagV + 0.30 * m - 0.85 * h, -1.0, 1.0);
        if (h > 0.30) v = Math.Min(v, 1.0 - 1.65 * h);

        return new SpotifyMoodTrackAnalysis(
            uri, HeuristicAnalyzerVersion, "ar", false,
            v, Math.Clamp(tagE, 0.0, 1.0), m, h, r, Math.Max(0.25 * r, pTitleBonus), 0.82, tagsCsv, DateTime.UtcNow);
    }

    private static List<string> ExtractCleanLines(LyricsResult? lyrics)
    {
        if (lyrics is null)
        {
            return [];
        }

        IEnumerable<string> raw = lyrics.SyncedLines.Count > 0
            ? lyrics.SyncedLines.Select(l => l.Text)
            : (lyrics.PlainLyrics ?? string.Empty).Split('\n');

        var list = new List<string>();
        foreach (var line in raw)
        {
            var cleaned = BracketAnnotationRegex().Replace(line, " ").Trim();
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                list.Add(cleaned);
            }
        }

        return list;
    }

    private static string DetectLanguage(List<string> lines)
    {
        int arabic = 0, latin = 0, other = 0;
        foreach (var line in lines)
        {
            foreach (var ch in line)
            {
                if (!char.IsLetter(ch)) continue;
                if (ch is >= '\u0600' and <= '\u06FF') arabic++;
                else if (ch is <= '\u024F') latin++;
                else other++;
            }
        }

        if (arabic > latin && arabic > other && arabic >= 12) return "ar";
        if (other > latin && other >= 15) return "other";
        return "en";
    }

    private static string NormalizeForPhrase(string line) =>
        PunctuationStripRegex().Replace(line.ToLowerInvariant(), " ")
            .Replace("'", string.Empty, StringComparison.Ordinal);

    private static string[] Tokenize(string line) =>
        NormalizeForPhrase(line).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static double[] ComputeLineWeights(List<string[]> lines)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var joinedLines = new string[lines.Count];

        for (var i = 0; i < lines.Count; i++)
        {
            var key = string.Join(' ', lines[i]);
            joinedLines[i] = key;
            counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;
        }

        var weights = new double[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            if (counts[joinedLines[i]] >= 2)
            {
                weights[i] = 2.2;
            }
            else if (i <= 1 || i >= lines.Count - 2)
            {
                weights[i] = 1.15;
            }
            else
            {
                weights[i] = 1.0;
            }
        }

        return weights;
    }

    private static bool HasInWindow(string[] tokens, int center, int radius, HashSet<string> vocab)
    {
        var start = Math.Max(0, center - radius);
        var end = Math.Min(tokens.Length - 1, center + radius);
        for (var i = start; i <= end; i++)
        {
            if (i != center && MatchesVocab(tokens[i], vocab))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRomanticVocativeInWindow(string[] tokens, int center, int radius)
    {
        var start = Math.Max(0, center - radius);
        var end = Math.Min(tokens.Length - 1, center + radius);
        for (var i = start; i <= end; i++)
        {
            if (i != center && tokens[i] is "baby" or "babe" or "darling" or "ex" or "lover")
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasNegationBefore(string[] tokens, int center, int lookback)
    {
        var start = Math.Max(0, center - lookback);
        for (var i = start; i < center; i++)
        {
            if (NegationTokens.Contains(tokens[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasLoveSafeObjectAhead(string[] tokens, int loveIndex, int lookahead)
    {
        var end = Math.Min(tokens.Length - 1, loveIndex + lookahead);
        for (var i = loveIndex + 1; i <= end; i++)
        {
            if (LoveSafeObjects.Contains(tokens[i]))
            {
                return true;
            }
        }

        return false;
    }
}
