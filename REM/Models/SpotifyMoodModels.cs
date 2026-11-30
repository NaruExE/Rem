namespace REM.Models;

public enum SpotifyMoodGuardrailTier
{
    Off,
    NoHeartbreak,
    NoRomance,
    StrictZeroHer,
    InstrumentalOnly
}

public sealed record SpotifyMoodGuardrailOption(SpotifyMoodGuardrailTier Tier, string Label, string Description)
{
    public override string ToString() => Label;

    public static readonly IReadOnlyList<SpotifyMoodGuardrailOption> All =
    [
        new(SpotifyMoodGuardrailTier.NoHeartbreak, "No Breakup / Heartbreak", "Blocks heartbreak, breakup pain & emotional longing; keeps upbeat & groovy tracks"),
        new(SpotifyMoodGuardrailTier.NoRomance, "No Heartbreak & No Love Songs", "Also blocks tender romance, crushes & devoted love songs"),
        new(SpotifyMoodGuardrailTier.StrictZeroHer, "Zero Relationships (Strict Clean)", "Blocks heartbreak, romance, partner/ex mentions (he/she/partner) & unverified lyrics"),
        new(SpotifyMoodGuardrailTier.InstrumentalOnly, "Instrumental & Beats Only", "Verified instrumentals, beats & vocals-free tracks only"),
        new(SpotifyMoodGuardrailTier.Off, "Off (Vibe & Energy Only)", "Ranks purely by mood energy & vibe without lyric filtering")
    ];
}

public sealed record SpotifyMoodTrackAnalysis(
    string TrackUri,
    int AnalyzerVersion,
    string LanguageCode,
    bool IsInstrumental,
    double Valence,
    double Energy,
    double Motivation,
    double HeartbreakRisk,
    double RomanceDensity,
    double FemalePronounDensity,
    double Confidence,
    string TopTagsCsv,
    DateTime AnalyzedAtUtc)
{
    public double PartnerDensity => FemalePronounDensity;

    public string[] TagArray => string.IsNullOrWhiteSpace(TopTagsCsv)
        ? []
        : TopTagsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed record SpotifyMoodPresetDefinition(
    string Key,
    string Title,
    string Subtitle,
    string AccentHex,
    double DefaultValence,
    double DefaultEnergy,
    double DefaultMotivation,
    double DefaultFamiliarity,
    SpotifyMoodGuardrailTier DefaultGuardrail,
    string[] SeedTags)
{
    public override string ToString() => Title;
}

public sealed record SpotifyMoodUserConfig(
    string MoodKey,
    double TargetValence,
    double TargetEnergy,
    double TargetMotivation,
    double FamiliarityRatio,
    SpotifyMoodGuardrailTier Guardrail);

public sealed record SpotifyMoodSemanticScores(
    double Heartbreak,
    double Yearning,
    double Romance,
    double GroovyPlayful,
    double Motivation,
    double HappyCarefree,
    double CalmFocus,
    bool UsedOnnx);

public sealed record SpotifyMoodTrackDebugInfo(
    double Valence,
    double Energy,
    double Motivation,
    double Heartbreak,
    double Romance,
    double FemalePronoun,
    double Confidence,
    double CompositeScore,
    bool IsInstrumental,
    string LanguageCode,
    string TagsDisplay,
    string Summary,
    SpotifyMoodSemanticScores? Semantic = null);

public sealed record SpotifyMoodGenerationResult(
    string MoodKey,
    SpotifyMoodGuardrailTier Guardrail,
    List<SpotifyTrackItem> Tracks,
    List<SpotifyTrackItem> ReserveTracks,
    Dictionary<string, SpotifyMoodTrackDebugInfo> DebugByUri,
    string StatsSummary);
